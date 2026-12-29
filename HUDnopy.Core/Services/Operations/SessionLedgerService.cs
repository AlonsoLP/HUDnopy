// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/SessionLedgerService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Live profitability ledger breaking down credits/hour by game
//              activity, rare G4/G5 materials, and persistent session history.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using HUDnopy.Models;
using HUDnopy.Storage.Repositories;

namespace HUDnopy.Services;

/// <summary>
/// Aggregates real-time earnings/costs and CR/h across combat, exobiology, exploration,
/// mining, trade, missions, and colonisation, with persistent SQLite WAL session history.
/// </summary>
public sealed class SessionLedgerService : ICommanderScopedService, IDisposable
{
    public const string LegacyFileName = "session-ledger.json";
    public const int MaxHistorySessions = 30;
    private const long MaxFileBytes = 2L * 1024 * 1024;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private static readonly string[] ActivityOrder =
    [
        "combat",
        "exobiology",
        "exploration",
        "mining",
        "trade",
        "missions",
        "colonisation"
    ];

    private static readonly string[] ActivityLabels =
    [
        "Combat",
        "Exobiology",
        "Exploration",
        "Mining",
        "Trade",
        "Missions",
        "Colonisation"
    ];

    private static readonly FrozenSet<string> TrackedEventTypes = new[]
    {
        "MiningRefined", "EjectCargo", "Died", "SelfDestruct", "Resurrect",
        "Bounty", "FactionKillBond", "RedeemVoucher", "SellOrganicData",
        "SellExplorationData", "MultiSellExplorationData", "MarketSell",
        "MarketBuy", "MissionCompleted", "ColonisationContribution",
        "MaterialCollected", "BackpackChange"
    }.ToFrozenSet(StringComparer.Ordinal);

    private sealed record CachedLedgerSnapshot(
        long Version,
        long ElapsedTenths,
        bool HideCredits,
        SessionLedgerSnapshot Snapshot);

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly GameEventHub _gameEvents;
    private CommanderHistoryDatabase? _historyDb;
    private SessionLedgerRepository? _repository;
    private string _storagePath;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioSync = new();

    private readonly Dictionary<string, long> _activityCredits = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _activityEvents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> _refinedTonsByCommodity = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _rareMaterials = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<SessionLedgerHistoryEntry> _history = new();

    private DateTimeOffset? _startedAtUtc;
    private DateTimeOffset? _lastActivityUtc;
    private long _saveVersion;
    private long _stateVersion;
    private CachedLedgerSnapshot? _cachedSnapshot;
    private int _rareMaterialsCollected;
    private int _totalEvents;
    private volatile bool _sessionClockRunning;
    private int _disposed;

    public event Action? LedgerUpdated;

    public SessionLedgerService(GameEventHub gameEvents, string? storageFilePath = null)
    {
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _storagePath = string.IsNullOrWhiteSpace(storageFilePath)
            ? HttpClientHeaderDefaults.GetRoamingDataPath(LegacyFileName)
            : storageFilePath;

        ResetCountersLocked();
        LoadFromDisk();
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    /// <summary>
    /// Isolates session ledger history to a specific commander profile directory.
    /// </summary>
    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string targetPath = Path.Combine(Path.GetFullPath(commanderDirectory.Trim()), LegacyFileName);

        lock (_syncLock)
        {
            if (string.Equals(_storagePath, targetPath, PathComparison))
                return;
        }

        lock (_ioSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            lock (_syncLock)
            {
                if (string.Equals(_storagePath, targetPath, PathComparison))
                    return;
            }

            var (newDb, newRepo, loaded, targetHasData) = OpenAndLoadRepository(targetPath, preferLegacyFile: false);
            CommanderHistoryDatabase? oldDb = _historyDb;
            _historyDb = newDb;
            _repository = newRepo;
            List<SessionLedgerHistoryEntry>? entriesToAdopt = null;

            lock (_syncLock)
            {
                if (string.Equals(_storagePath, targetPath, PathComparison))
                {
                    _historyDb = oldDb;
                    _repository = oldDb is not null ? new SessionLedgerRepository(oldDb) : null;
                    newDb?.Dispose();
                    return;
                }

                _storagePath = targetPath;
                _saveVersion++;

                if (targetHasData)
                {
                    _history.Clear();
                    _history.AddRange(loaded);
                    ResetCountersLocked();
                }
                else if (isInitialAdoption && newRepo is not null)
                {
                    if (_history.Count > 0)
                        entriesToAdopt = _history.Select(static h => h.Snapshot()).ToList();
                }
                else
                {
                    _history.Clear();
                    ResetCountersLocked();
                }
                Interlocked.Increment(ref _stateVersion);
            }

            if (entriesToAdopt is not null && newRepo is not null)
            {
                try { newRepo.ReplaceAll(entriesToAdopt); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("SessionLedger", $"Failed saving ledger history: {ex.Message}"); }
            }

            oldDb?.Dispose();
        }

        PublishLedgerUpdated();
    }

    /// <summary>
    /// Reloads session ledger history from SQLite (or migrates a freshly imported JSON file).
    /// </summary>
    public void ReloadFromDisk()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_ioSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            string path;
            lock (_syncLock)
                path = _storagePath;
            var loaded = EnsureRepositoryAndLoadLocked(path, preferLegacyFile: true, out _);
            lock (_syncLock)
            {
                _history.Clear();
                if (loaded.Count > 0)
                    _history.AddRange(loaded);
                ResetCountersLocked();
            }
        }

        PublishLedgerUpdated();
    }

    public SessionLedgerSnapshot GetSnapshot() => GetSnapshot(hideCredits: false);

    public SessionLedgerSnapshot GetSnapshot(bool hideCredits)
    {
        if (!_sessionClockRunning)
        {
            var idleCached = Volatile.Read(ref _cachedSnapshot);
            long curVer = Volatile.Read(ref _stateVersion);
            if (idleCached is not null &&
                idleCached.Version == curVer &&
                idleCached.ElapsedTenths == 0L &&
                idleCached.HideCredits == hideCredits)
            {
                return idleCached.Snapshot;
            }
        }

        lock (_syncLock)
        {
            long version = Volatile.Read(ref _stateVersion);
            double elapsedMinutes = ComputeElapsedMinutesLocked(DateTimeOffset.UtcNow);
            long elapsedTenths = _startedAtUtc.HasValue
                ? (long)Math.Round(elapsedMinutes * 10.0, MidpointRounding.AwayFromZero)
                : 0L;

            var cached = Volatile.Read(ref _cachedSnapshot);
            if (cached is not null &&
                cached.Version == version &&
                cached.ElapsedTenths == elapsedTenths &&
                cached.HideCredits == hideCredits)
            {
                return cached.Snapshot;
            }

            double billingHours = _totalEvents > 0 ? Math.Max(elapsedMinutes, 1.0) / 60.0 : 0.0;

            var rows = new List<SessionLedgerActivityRow>(ActivityOrder.Length);
            long totalNet = 0;
            for (int i = 0; i < ActivityOrder.Length; i++)
            {
                string key = ActivityOrder[i];
                long net = _activityCredits.GetValueOrDefault(key);
                int count = _activityEvents.GetValueOrDefault(key);
                long crPerHour = SafeCreditsPerHour(net, billingHours);
                totalNet = SaturatingAddSigned(totalNet, net);
                rows.Add(new SessionLedgerActivityRow
                {
                    ActivityKey = key,
                    ActivityLabel = ActivityLabels[i],
                    NetCredits = hideCredits ? 0 : net,
                    CreditsPerHour = hideCredits ? 0 : crPerHour,
                    EventCount = count
                });
            }

            long totalCrPerHour = SafeCreditsPerHour(totalNet, billingHours);
            long histAvg = _history.Count > 0
                ? JournalEventHelpers.ClampDoubleToInt64(_history.Average(static h => (double)h.CreditsPerHour))
                : 0;
            double? deltaPct = !hideCredits && _history.Count > 0 && histAvg > 0 && _totalEvents > 0
                ? Math.Round((((double)totalCrPerHour - histAvg) * 100.0) / histAvg, 1)
                : null;

            var snap = new SessionLedgerSnapshot
            {
                StartedAtUtc = _startedAtUtc,
                ElapsedMinutes = Math.Round(elapsedMinutes, 1),
                TotalNetCredits = hideCredits ? 0 : totalNet,
                TotalCreditsPerHour = hideCredits ? 0 : totalCrPerHour,
                HistoricalAvgCreditsPerHour = hideCredits ? 0 : histAvg,
                DeltaVsAveragePercent = deltaPct,
                RareMaterialsCollected = _rareMaterialsCollected,
                TopRareMaterials = _rareMaterials
                    .OrderByDescending(static kv => kv.Value)
                    .Take(8)
                    .Select(static kv => $"{kv.Key} ×{kv.Value}")
                    .ToList(),
                Activities = rows,
                RecentSessions = _history
                    .OrderByDescending(static h => h.EndedAtUtc)
                    .Take(MaxHistorySessions)
                    .Select(h =>
                    {
                        var copy = h.Snapshot();
                        if (hideCredits)
                        {
                            copy.TotalNetCredits = 0;
                            copy.CreditsPerHour = 0;
                        }
                        return copy;
                    })
                    .ToList()
            };

            Volatile.Write(ref _cachedSnapshot, new CachedLedgerSnapshot(version, elapsedTenths, hideCredits, snap));
            return snap;
        }
    }

    public bool ArchiveAndResetSession()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        bool archived = false;
        SessionLedgerHistoryEntry? archivedEntry = null;
        string savePath;
        long version = 0;

        lock (_syncLock)
        {
            savePath = _storagePath;
            if (_totalEvents > 0 || _rareMaterialsCollected > 0 || _activityCredits.Values.Any(static v => v != 0))
            {
                DateTimeOffset endUtc = DateTimeOffset.UtcNow;
                double elapsedMinutes = Math.Max(1.0, ComputeElapsedMinutesLocked(endUtc));
                long totalNet = 0;
                foreach (long v in _activityCredits.Values)
                    totalNet = SaturatingAddSigned(totalNet, v);
                long crPerHour = SafeCreditsPerHour(totalNet, elapsedMinutes / 60.0);
                string topActivity = _activityCredits
                    .Where(static kv => kv.Value > 0)
                    .OrderByDescending(static kv => kv.Value)
                    .Select(static kv => kv.Key)
                    .FirstOrDefault() ?? (_activityEvents
                    .Where(static kv => kv.Value > 0)
                    .OrderByDescending(static kv => kv.Value)
                    .Select(static kv => kv.Key)
                    .FirstOrDefault() ?? "general");

                archivedEntry = new SessionLedgerHistoryEntry
                {
                    StartedAtUtc = _startedAtUtc ?? endUtc,
                    EndedAtUtc = endUtc,
                    DurationMinutes = Math.Round(elapsedMinutes, 1),
                    TotalNetCredits = totalNet,
                    CreditsPerHour = crPerHour,
                    RareMaterialsCollected = _rareMaterialsCollected,
                    TopActivity = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(topActivity)
                };
                _history.Add(archivedEntry);
                while (_history.Count > SessionLedgerRepository.MaxPersistedSessions)
                    _history.RemoveAt(0);

                version = ++_saveVersion;
                archived = true;
            }

            ResetCountersLocked();
        }

        if (archivedEntry is not null)
            PersistArchivedEntry(savePath, version, archivedEntry);

        PublishLedgerUpdated();
        return archived;
    }

    public string ExportCsv(bool hideCredits = false)
    {
        var snap = GetSnapshot(hideCredits);
        var sb = new StringBuilder();
        sb.AppendLine("Scope,ActivityOrSession,NetCredits,CreditsPerHour,EventCount,RareMaterials,DurationMinutes");
        foreach (var row in snap.Activities)
        {
            sb.Append("CurrentSession,");
            sb.Append(JournalEventHelpers.EscapeCsvCell(row.ActivityLabel)).Append(',');
            sb.Append(row.NetCredits.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(row.CreditsPerHour.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(row.EventCount.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(snap.RareMaterialsCollected.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(snap.ElapsedMinutes.ToString("0.0", CultureInfo.InvariantCulture)).AppendLine();
        }
        foreach (var h in snap.RecentSessions)
        {
            sb.Append("History,");
            sb.Append(JournalEventHelpers.EscapeCsvCell(string.Create(CultureInfo.InvariantCulture, $"{h.EndedAtUtc.ToUniversalTime():yyyy-MM-dd HH:mm} ({h.TopActivity})"))).Append(',');
            sb.Append(h.TotalNetCredits.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(h.CreditsPerHour.ToString(CultureInfo.InvariantCulture)).Append(",0,");
            sb.Append(h.RareMaterialsCollected.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(h.DurationMinutes.ToString("0.0", CultureInfo.InvariantCulture)).AppendLine();
        }
        return sb.ToString();
    }

    public string ExportMarkdown(bool hideCredits = false)
    {
        var snap = GetSnapshot(hideCredits);
        var sb = new StringBuilder();
        sb.AppendLine("# HUDnopy Session Profitability Ledger");
        sb.AppendLine();
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"- **Session Net:** {snap.TotalNetCredits:N0} CR ({snap.TotalCreditsPerHour:N0} CR/h)"));
        sb.AppendLine(string.Create(
            CultureInfo.InvariantCulture,
            $"- **Duration:** {snap.ElapsedMinutes:0.0} min · **Rare G4/G5 Materials:** {snap.RareMaterialsCollected}"));
        if (snap.HistoricalAvgCreditsPerHour > 0)
        {
            string deltaPart = snap.DeltaVsAveragePercent is double d
                ? $" ({(d >= 0 ? "+" : "")}{d.ToString("0.0", CultureInfo.InvariantCulture)}%)"
                : "";
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"- **Historical Avg:** {snap.HistoricalAvgCreditsPerHour:N0} CR/h{deltaPart}"));
        }
        sb.AppendLine();
        sb.AppendLine("| Activity | Net CR | CR/h | Events |");
        sb.AppendLine("| --- | ---: | ---: | ---: |");
        foreach (var row in snap.Activities)
        {
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"| {row.ActivityLabel} | {row.NetCredits:N0} | {row.CreditsPerHour:N0} | {row.EventCount} |"));
        }
        return sb.ToString();
    }

    internal void RecordEvent(string eventType, JsonElement data, DateTimeOffset timestamp)
    {
        if (Volatile.Read(ref _disposed) != 0 || data.ValueKind != JsonValueKind.Object)
            return;

        if (!TrackedEventTypes.Contains(eventType))
            return;

        bool updated = false;
        DateTimeOffset utc = timestamp == default ? DateTimeOffset.UtcNow : timestamp.ToUniversalTime();

        lock (_syncLock)
        {
            switch (eventType)
            {
                case "MiningRefined":
                    {
                        string commodity = EliteFileWatcherService.NormalizeCommodityKey(
                            JsonElementExtensions.GetStr(data, "Type") ??
                            JsonElementExtensions.GetStr(data, "Type_Localised") ??
                            "");
                        if (!string.IsNullOrEmpty(commodity))
                        {
                            _refinedTonsByCommodity[commodity] = _refinedTonsByCommodity.GetValueOrDefault(commodity) + 1;
                            AddActivityLocked("mining", 0, utc);
                            updated = true;
                        }
                        break;
                    }

                case "EjectCargo":
                    {
                        string commodity = EliteFileWatcherService.NormalizeCommodityKey(
                            JsonElementExtensions.GetStr(data, "Type") ??
                            JsonElementExtensions.GetStr(data, "Type_Localised") ??
                            "");
                        int count = (int)Math.Clamp(JsonElementExtensions.GetLong(data, "Count") ?? 1, 1, int.MaxValue);
                        if (!string.IsNullOrEmpty(commodity) &&
                            _refinedTonsByCommodity.TryGetValue(commodity, out int avail) &&
                            avail > 0)
                        {
                            int next = avail - count;
                            if (next > 0)
                                _refinedTonsByCommodity[commodity] = next;
                            else
                                _refinedTonsByCommodity.Remove(commodity);
                        }
                        break;
                    }

                case "Died":
                case "SelfDestruct":
                    _refinedTonsByCommodity.Clear();
                    break;

                case "Resurrect":
                    {
                        _refinedTonsByCommodity.Clear();
                        long rebuyCost = JsonElementExtensions.GetLong(data, "Cost") ?? 0;
                        if (rebuyCost > 0)
                        {
                            AddActivityLocked("combat", -rebuyCost, utc);
                            updated = true;
                        }
                        break;
                    }

                case "Bounty":
                    {
                        long reward = JsonElementExtensions.GetLong(data, "TotalReward") ?? 0;
                        if (reward <= 0 &&
                            data.TryGetProperty("Rewards", out var rewards) &&
                            rewards.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var r in rewards.EnumerateArray())
                                reward = JournalEventHelpers.SaturatingAdd(reward, JsonElementExtensions.GetLong(r, "Reward") ?? 0, 0, 0);
                        }
                        if (reward > 0)
                        {
                            AddActivityLocked("combat", reward, utc);
                            updated = true;
                        }
                        break;
                    }

                case "FactionKillBond":
                    {
                        long reward = JsonElementExtensions.GetLong(data, "Reward") ?? 0;
                        if (reward > 0)
                        {
                            AddActivityLocked("combat", reward, utc);
                            updated = true;
                        }
                        break;
                    }

                case "RedeemVoucher":
                    {
                        string? vType = JsonElementExtensions.GetStr(data, "Type");
                        long amount = JsonElementExtensions.GetLong(data, "Amount") ?? 0;
                        if (amount > 0)
                        {
                            if (string.Equals(vType, "trade", StringComparison.OrdinalIgnoreCase))
                            {
                                AddActivityLocked("trade", amount, utc);
                                updated = true;
                            }
                            else if (string.Equals(vType, "scannable", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(vType, "codex", StringComparison.OrdinalIgnoreCase))
                            {
                                AddActivityLocked("exploration", amount, utc);
                                updated = true;
                            }
                        }
                        break;
                    }

                case "SellOrganicData":
                    {
                        long earned = JsonElementExtensions.GetLong(data, "TotalEarnings") ?? 0;
                        if (earned <= 0 &&
                            data.TryGetProperty("BioData", out var bio) &&
                            bio.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in bio.EnumerateArray())
                            {
                                earned = JournalEventHelpers.SaturatingAdd(
                                    earned,
                                    Math.Max(0L, JsonElementExtensions.GetLong(item, "Value") ?? 0),
                                    Math.Max(0L, JsonElementExtensions.GetLong(item, "Bonus") ?? 0),
                                    0);
                            }
                        }
                        if (earned > 0)
                        {
                            AddActivityLocked("exobiology", earned, utc);
                            updated = true;
                        }
                        break;
                    }

                case "SellExplorationData":
                case "MultiSellExplorationData":
                    {
                        long earned = JsonElementExtensions.GetLong(data, "TotalEarnings") ?? 0;
                        if (earned <= 0)
                            earned = JsonElementExtensions.GetLong(data, "BaseValue") ?? 0;
                        if (earned > 0)
                        {
                            AddActivityLocked("exploration", earned, utc);
                            updated = true;
                        }
                        break;
                    }

                case "MarketSell":
                    {
                        long sale = JsonElementExtensions.GetLong(data, "TotalSale") ?? 0;
                        long count = JsonElementExtensions.GetLong(data, "Count") ?? 0;
                        string commodity = EliteFileWatcherService.NormalizeCommodityKey(
                            JsonElementExtensions.GetStr(data, "Type") ??
                            JsonElementExtensions.GetStr(data, "Type_Localised") ??
                            "");
                        if (sale > 0)
                        {
                            int minedAvailable = !string.IsNullOrEmpty(commodity)
                                ? _refinedTonsByCommodity.GetValueOrDefault(commodity)
                                : 0;
                            if (minedAvailable > 0 && count > 0)
                            {
                                int minedUsed = (int)Math.Min(count, minedAvailable);
                                int remaining = minedAvailable - minedUsed;
                                if (remaining > 0)
                                    _refinedTonsByCommodity[commodity] = remaining;
                                else
                                    _refinedTonsByCommodity.Remove(commodity);
                                long minedCredits = minedUsed >= count
                                    ? sale
                                    : (long)Math.Clamp(Math.Round((decimal)sale * minedUsed / count, MidpointRounding.AwayFromZero), 0m, sale);
                                long tradeCredits = sale - minedCredits;
                                AddActivityLocked("mining", minedCredits, utc);
                                if (tradeCredits > 0)
                                    AddActivityLocked("trade", tradeCredits, utc);
                            }
                            else
                            {
                                AddActivityLocked("trade", sale, utc);
                            }
                            updated = true;
                        }
                        break;
                    }

                case "MarketBuy":
                    {
                        long cost = JsonElementExtensions.GetLong(data, "TotalCost") ?? 0;
                        if (cost > 0)
                        {
                            AddActivityLocked("trade", -cost, utc);
                            updated = true;
                        }
                        break;
                    }

                case "MissionCompleted":
                    {
                        long reward = JsonElementExtensions.GetLong(data, "Reward") ?? 0;
                        if (reward > 0)
                        {
                            AddActivityLocked("missions", reward, utc);
                            updated = true;
                        }
                        break;
                    }

                case "ColonisationContribution":
                    {
                        long reward = JsonElementExtensions.GetLong(data, "Reward") ?? 0;
                        AddActivityLocked("colonisation", reward, utc);
                        updated = true;
                        break;
                    }

                case "MaterialCollected":
                    {
                        string category = JsonElementExtensions.GetStr(data, "Category") ?? "";
                        string rawName = JsonElementExtensions.GetStr(data, "Name") ?? "";
                        string dispName = JsonElementExtensions.GetStr(data, "Name_Localised") ?? rawName;
                        int count = (int)Math.Clamp(JsonElementExtensions.GetLong(data, "Count") ?? 1, 1, int.MaxValue);
                        int grade = 0;
                        if (MaterialMetadataCatalog.TryGetGrade(category, rawName, out int catGrade))
                            grade = catGrade;
                        else if (JsonElementExtensions.GetLong(data, "Grade") is { } explicitGrade)
                            grade = (int)explicitGrade;

                        if (grade >= 4)
                        {
                            string label = string.IsNullOrWhiteSpace(dispName) ? rawName : dispName;
                            if (!string.IsNullOrWhiteSpace(label))
                            {
                                TouchClockLocked(utc);
                                _rareMaterialsCollected = (int)Math.Min((long)_rareMaterialsCollected + count, int.MaxValue);
                                _rareMaterials[label] = (int)Math.Min((long)_rareMaterials.GetValueOrDefault(label) + count, int.MaxValue);
                                updated = true;
                            }
                        }
                        break;
                    }

                case "BackpackChange":
                    {
                        if (data.TryGetProperty("Added", out var added) && added.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var item in added.EnumerateArray())
                            {
                                string type = JsonElementExtensions.GetStr(item, "Type") ?? "";
                                string name = JsonElementExtensions.GetStr(item, "Name") ?? "";
                                string disp = JsonElementExtensions.GetStr(item, "Name_Localised") ?? name;
                                int count = (int)Math.Clamp(JsonElementExtensions.GetLong(item, "Count") ?? 1, 1, int.MaxValue);
                                if (type.Equals("Data", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(disp))
                                {
                                    TouchClockLocked(utc);
                                    _rareMaterialsCollected = (int)Math.Min((long)_rareMaterialsCollected + count, int.MaxValue);
                                    _rareMaterials[disp] = (int)Math.Min((long)_rareMaterials.GetValueOrDefault(disp) + count, int.MaxValue);
                                    updated = true;
                                }
                            }
                        }
                        break;
                    }
            }

            if (updated)
                Interlocked.Increment(ref _stateVersion);
        }

        if (updated)
            PublishLedgerUpdated();
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || gameEvent.IsHistorical || gameEvent.IsReplay)
            return;

        RecordEvent(gameEvent.EventType, gameEvent.Data, gameEvent.Timestamp);
    }

    private static long SafeCreditsPerHour(long netCredits, double billingHours)
    {
        if (!double.IsFinite(billingHours) || billingHours <= 0.0)
            return 0;
        double rate = netCredits / billingHours;
        if (!double.IsFinite(rate))
            return 0;
        double clamped = Math.Clamp(rate, -4_000_000_000_000_000d, 4_000_000_000_000_000d);
        return (long)Math.Round(clamped);
    }

    private static long SaturatingAddSigned(long current, long delta) =>
        (long)Int128.Clamp((Int128)current + delta, long.MinValue, long.MaxValue);

    private void AddActivityLocked(string activityKey, long deltaCredits, DateTimeOffset utc)
    {
        TouchClockLocked(utc);
        _activityCredits[activityKey] = SaturatingAddSigned(_activityCredits.GetValueOrDefault(activityKey), deltaCredits);
        _activityEvents[activityKey] = _activityEvents.GetValueOrDefault(activityKey) + 1;
        _totalEvents++;
    }

    private void TouchClockLocked(DateTimeOffset utc)
    {
        if (_startedAtUtc is null || utc < _startedAtUtc.Value)
            _startedAtUtc = utc;
        if (_lastActivityUtc is null || utc > _lastActivityUtc.Value)
            _lastActivityUtc = utc;
        _sessionClockRunning = true;
    }

    private double ComputeElapsedMinutesLocked(DateTimeOffset nowUtc)
    {
        if (_startedAtUtc is null)
            return 0.0;
        DateTimeOffset end = _lastActivityUtc.HasValue && _lastActivityUtc.Value > nowUtc ? _lastActivityUtc.Value : nowUtc;
        return Math.Max(0.0, (end - _startedAtUtc.Value).TotalMinutes);
    }

    private void ResetCountersLocked()
    {
        _startedAtUtc = null;
        _lastActivityUtc = null;
        _sessionClockRunning = false;
        _rareMaterialsCollected = 0;
        _totalEvents = 0;
        _refinedTonsByCommodity.Clear();
        _rareMaterials.Clear();
        foreach (string key in ActivityOrder)
        {
            _activityCredits[key] = 0;
            _activityEvents[key] = 0;
        }
        Interlocked.Increment(ref _stateVersion);
    }

    private void LoadFromDisk()
    {
        lock (_ioSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            string path;
            lock (_syncLock)
                path = _storagePath;
            var loaded = EnsureRepositoryAndLoadLocked(path, preferLegacyFile: false, out _);
            if (loaded.Count == 0)
                return;
            lock (_syncLock)
            {
                _history.Clear();
                _history.AddRange(loaded);
                Interlocked.Increment(ref _stateVersion);
            }
        }
    }

    private List<SessionLedgerHistoryEntry> EnsureRepositoryAndLoadLocked(string legacyJsonPath, bool preferLegacyFile, out bool hasData)
    {
        string dbPath = CommanderHistoryDatabase.ResolveDatabasePath(legacyJsonPath, LegacyFileName);
        if (_historyDb is null || !string.Equals(_historyDb.DbPath, dbPath, PathComparison))
        {
            var oldDb = _historyDb;
            var (newDb, newRepo, loaded, targetHasData) = OpenAndLoadRepository(legacyJsonPath, preferLegacyFile);
            _historyDb = newDb;
            _repository = newRepo;
            oldDb?.Dispose();
            hasData = targetHasData;
            return loaded;
        }

        return MigrateAndLoadFromRepository(_repository!, legacyJsonPath, preferLegacyFile, out hasData);
    }

    private static (CommanderHistoryDatabase? Db, SessionLedgerRepository? Repo, List<SessionLedgerHistoryEntry> Entries, bool HasData) OpenAndLoadRepository(
        string legacyJsonPath,
        bool preferLegacyFile)
    {
        string dbPath = CommanderHistoryDatabase.ResolveDatabasePath(legacyJsonPath, LegacyFileName);
        CommanderHistoryDatabase? db = null;
        try
        {
            db = new CommanderHistoryDatabase(dbPath);
            var repo = new SessionLedgerRepository(db);
            var entries = MigrateAndLoadFromRepository(repo, legacyJsonPath, preferLegacyFile, out bool hasData);
            return (db, repo, entries, hasData);
        }
        catch (Exception ex)
        {
            db?.Dispose();
            AppDiagnosticsLogger.Warn("SessionLedger", $"Failed opening ledger SQLite DB '{dbPath}': {ex.Message}");
            return (null, null, new List<SessionLedgerHistoryEntry>(), File.Exists(legacyJsonPath) || File.Exists(dbPath));
        }
    }

    private static List<SessionLedgerHistoryEntry> MigrateAndLoadFromRepository(
        SessionLedgerRepository repo,
        string legacyJsonPath,
        bool preferLegacyFile,
        out bool hasData)
    {
        bool migratedFromLegacy = false;
        bool legacyFileOnDisk = File.Exists(legacyJsonPath);
        if (legacyFileOnDisk && !JournalEventHelpers.HasReparsePointInPath(legacyJsonPath) && (preferLegacyFile || !repo.HasAnyRows()))
        {
            var legacy = ReadHistoryFromDisk(legacyJsonPath);
            if (legacy is not null)
            {
                try
                {
                    repo.ReplaceAll(legacy, recordLegacyMigrationFromFile: Path.GetFileName(legacyJsonPath));
                    CommanderHistoryDatabase.BackupMigratedJsonFile(legacyJsonPath);
                    migratedFromLegacy = true;
                }
                catch (Exception ex)
                {
                    AppDiagnosticsLogger.Warn("SessionLedger", $"Failed migrating legacy ledger history to SQLite: {ex.Message}");
                }
            }
        }

        try
        {
            var loaded = repo.LoadHistory();
            hasData = loaded.Count > 0 || migratedFromLegacy || legacyFileOnDisk;
            return loaded;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("SessionLedger", $"Failed loading ledger history from SQLite: {ex.Message}");
            hasData = migratedFromLegacy || legacyFileOnDisk;
            return new List<SessionLedgerHistoryEntry>();
        }
    }

    private static List<SessionLedgerHistoryEntry>? ReadHistoryFromDisk(string path)
    {
        try
        {
            if (!File.Exists(path) || JournalEventHelpers.HasReparsePointInPath(path))
                return null;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxFileBytes)
                return null;

            string json = File.ReadAllText(path, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<SessionLedgerHistoryEntry>>(json, JsonOptions);
            if (list is null)
                return null;

            var sanitized = new List<SessionLedgerHistoryEntry>();
            foreach (var entry in list.Where(static e => e is not null).TakeLast(SessionLedgerRepository.MaxPersistedSessions))
            {
                double dur = double.IsFinite(entry.DurationMinutes) ? Math.Max(0.0, entry.DurationMinutes) : 0.0;
                sanitized.Add(new SessionLedgerHistoryEntry
                {
                    StartedAtUtc = entry.StartedAtUtc == default ? DateTimeOffset.UtcNow : entry.StartedAtUtc.ToUniversalTime(),
                    EndedAtUtc = entry.EndedAtUtc == default ? DateTimeOffset.UtcNow : entry.EndedAtUtc.ToUniversalTime(),
                    DurationMinutes = dur,
                    TotalNetCredits = entry.TotalNetCredits,
                    CreditsPerHour = entry.CreditsPerHour,
                    RareMaterialsCollected = Math.Max(0, entry.RareMaterialsCollected),
                    TopActivity = string.IsNullOrWhiteSpace(entry.TopActivity) ? "General" : entry.TopActivity.Trim()
                });
            }
            return sanitized;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("SessionLedger", $"Failed loading ledger history: {ex.Message}");
            return null;
        }
    }

    private void PersistArchivedEntry(string path, long version, SessionLedgerHistoryEntry entry)
    {
        try
        {
            lock (_ioSync)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                lock (_syncLock)
                {
                    if (!string.Equals(_storagePath, path, PathComparison) || version != _saveVersion)
                        return;
                }
                var repo = _repository;
                if (repo is null)
                {
                    string dbPath = CommanderHistoryDatabase.ResolveDatabasePath(path, LegacyFileName);
                    _historyDb = new CommanderHistoryDatabase(dbPath);
                    _repository = new SessionLedgerRepository(_historyDb);
                    repo = _repository;
                }
                repo.AppendSession(entry);
            }
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("SessionLedger", $"Failed saving ledger history: {ex.Message}");
        }
    }

    private void PublishLedgerUpdated()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(LedgerUpdated))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("SessionLedger", $"LedgerUpdated subscriber failed: {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        lock (_ioSync)
        {
            _historyDb?.Dispose();
            _historyDb = null;
            _repository = null;
        }
    }
}
