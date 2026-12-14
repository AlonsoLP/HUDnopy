// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/SessionLedgerService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Live profitability ledger breaking down credits/hour by game
//              activity, rare G4/G5 materials, and persistent session history.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Aggregates real-time earnings/costs and CR/h across combat, exobiology, exploration,
/// mining, trade, missions, and colonisation, with persistent historical comparison.
/// </summary>
public sealed class SessionLedgerService : ICommanderScopedService, IDisposable
{
    public const int MaxHistorySessions = 30;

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

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly GameEventHub _gameEvents;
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
    private int _rareMaterialsCollected;
    private int _totalEvents;
    private int _disposed;

    public event Action? LedgerUpdated;

    public SessionLedgerService(GameEventHub gameEvents, string? storageFilePath = null)
    {
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _storagePath = string.IsNullOrWhiteSpace(storageFilePath)
            ? HttpClientHeaderDefaults.GetRoamingDataPath("session-ledger.json")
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

        string targetPath = Path.Combine(Path.GetFullPath(commanderDirectory.Trim()), "session-ledger.json");
        string? jsonToSave = null;

        lock (_syncLock)
        {
            if (string.Equals(_storagePath, targetPath, StringComparison.OrdinalIgnoreCase))
                return;

            _storagePath = targetPath;
            if (File.Exists(targetPath))
            {
                _history.Clear();
                LoadFromDiskLocked(targetPath);
                ResetCountersLocked();
            }
            else if (isInitialAdoption && _history.Count > 0)
            {
                jsonToSave = SerializeHistoryLocked();
            }
            else if (!isInitialAdoption)
            {
                _history.Clear();
                ResetCountersLocked();
            }
        }

        if (jsonToSave is not null)
            SaveHistoryJson(targetPath, jsonToSave);

        LedgerUpdated?.Invoke();
    }

    /// <summary>
    /// Reloads session ledger history from disk (e.g. after importing a profile bundle).
    /// </summary>
    public void ReloadFromDisk()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_syncLock)
        {
            _history.Clear();
            LoadFromDiskLocked(_storagePath);
            ResetCountersLocked();
        }

        if (Volatile.Read(ref _disposed) == 0)
            LedgerUpdated?.Invoke();
    }

    public SessionLedgerSnapshot GetSnapshot()
    {
        lock (_syncLock)
        {
            double elapsedMinutes = ComputeElapsedMinutesLocked(DateTimeOffset.UtcNow);
            double billingHours = _totalEvents > 0 ? Math.Max(elapsedMinutes, 1.0) / 60.0 : 0.0;

            var rows = new List<SessionLedgerActivityRow>(ActivityOrder.Length);
            long totalNet = 0;
            foreach (string key in ActivityOrder)
            {
                long net = _activityCredits.GetValueOrDefault(key);
                int count = _activityEvents.GetValueOrDefault(key);
                long crPerHour = billingHours > 0 ? (long)Math.Round(net / billingHours) : 0;
                totalNet += net;
                rows.Add(new SessionLedgerActivityRow
                {
                    ActivityKey = key,
                    ActivityLabel = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(key),
                    NetCredits = net,
                    CreditsPerHour = crPerHour,
                    EventCount = count
                });
            }

            long totalCrPerHour = billingHours > 0 ? (long)Math.Round(totalNet / billingHours) : 0;
            long histAvg = _history.Count > 0
                ? (long)Math.Round(_history.Average(static h => (double)h.CreditsPerHour))
                : 0;
            double? deltaPct = _history.Count > 0 && histAvg > 0 && _totalEvents > 0
                ? Math.Round(((totalCrPerHour - histAvg) * 100.0) / histAvg, 1)
                : null;

            return new SessionLedgerSnapshot
            {
                StartedAtUtc = _startedAtUtc,
                ElapsedMinutes = Math.Round(elapsedMinutes, 1),
                TotalNetCredits = totalNet,
                TotalCreditsPerHour = totalCrPerHour,
                HistoricalAvgCreditsPerHour = histAvg,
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
                    .Select(static h => h.Snapshot())
                    .ToList()
            };
        }
    }

    public bool ArchiveAndResetSession()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return false;

        bool archived = false;
        string? jsonToSave = null;
        string savePath;

        lock (_syncLock)
        {
            savePath = _storagePath;
            if (_totalEvents > 0 || _rareMaterialsCollected > 0 || _activityCredits.Values.Any(static v => v != 0))
            {
                DateTimeOffset endUtc = DateTimeOffset.UtcNow;
                double elapsedMinutes = Math.Max(1.0, ComputeElapsedMinutesLocked(endUtc));
                long totalNet = _activityCredits.Values.Sum();
                long crPerHour = (long)Math.Round(totalNet / (elapsedMinutes / 60.0));
                string topActivity = _activityCredits
                    .Where(static kv => kv.Value > 0)
                    .OrderByDescending(static kv => kv.Value)
                    .Select(static kv => kv.Key)
                    .FirstOrDefault() ?? (_activityEvents
                    .Where(static kv => kv.Value > 0)
                    .OrderByDescending(static kv => kv.Value)
                    .Select(static kv => kv.Key)
                    .FirstOrDefault() ?? "general");

                _history.Add(new SessionLedgerHistoryEntry
                {
                    StartedAtUtc = _startedAtUtc ?? endUtc,
                    EndedAtUtc = endUtc,
                    DurationMinutes = Math.Round(elapsedMinutes, 1),
                    TotalNetCredits = totalNet,
                    CreditsPerHour = crPerHour,
                    RareMaterialsCollected = _rareMaterialsCollected,
                    TopActivity = CultureInfo.InvariantCulture.TextInfo.ToTitleCase(topActivity)
                });
                while (_history.Count > MaxHistorySessions)
                    _history.RemoveAt(0);

                jsonToSave = SerializeHistoryLocked();
                archived = true;
            }

            ResetCountersLocked();
        }

        if (jsonToSave is not null)
            SaveHistoryJson(savePath, jsonToSave);

        LedgerUpdated?.Invoke();
        return archived;
    }

    public string ExportCsv()
    {
        var snap = GetSnapshot();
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
            sb.Append(JournalEventHelpers.EscapeCsvCell($"{h.EndedAtUtc:yyyy-MM-dd HH:mm} ({h.TopActivity})")).Append(',');
            sb.Append(h.TotalNetCredits.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(h.CreditsPerHour.ToString(CultureInfo.InvariantCulture)).Append(",0,");
            sb.Append(h.RareMaterialsCollected.ToString(CultureInfo.InvariantCulture)).Append(',');
            sb.Append(h.DurationMinutes.ToString("0.0", CultureInfo.InvariantCulture)).AppendLine();
        }
        return sb.ToString();
    }

    public string ExportMarkdown()
    {
        var snap = GetSnapshot();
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
        if (Volatile.Read(ref _disposed) != 0)
            return;

        bool updated = false;
        DateTimeOffset utc = timestamp.ToUniversalTime();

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
                        int count = (int)Math.Max(1, JsonElementExtensions.GetLong(data, "Count") ?? 1);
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
                                reward += JsonElementExtensions.GetLong(r, "Reward") ?? 0;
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
                                earned += (JsonElementExtensions.GetLong(item, "Value") ?? 0) +
                                          (JsonElementExtensions.GetLong(item, "Bonus") ?? 0);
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
                                _refinedTonsByCommodity[commodity] = minedAvailable - minedUsed;
                                long minedCredits = (long)Math.Round(sale * ((double)minedUsed / count));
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
                        int count = (int)Math.Max(1, JsonElementExtensions.GetLong(data, "Count") ?? 1);
                        int grade = 0;
                        if (MaterialMetadataCatalog.TryGetGrade(category, rawName, out int catGrade))
                            grade = catGrade;
                        else if (JsonElementExtensions.GetLong(data, "Grade") is { } explicitGrade)
                            grade = (int)explicitGrade;

                        if (grade >= 4)
                        {
                            TouchClockLocked(utc);
                            _rareMaterialsCollected += count;
                            string label = string.IsNullOrWhiteSpace(dispName) ? rawName : dispName;
                            _rareMaterials[label] = _rareMaterials.GetValueOrDefault(label) + count;
                            updated = true;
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
                                int count = (int)Math.Max(1, JsonElementExtensions.GetLong(item, "Count") ?? 1);
                                if (type.Equals("Data", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(disp))
                                {
                                    TouchClockLocked(utc);
                                    _rareMaterialsCollected += count;
                                    _rareMaterials[disp] = _rareMaterials.GetValueOrDefault(disp) + count;
                                    updated = true;
                                }
                            }
                        }
                        break;
                    }
            }
        }

        if (updated)
            LedgerUpdated?.Invoke();
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || gameEvent.IsHistorical || gameEvent.IsReplay)
            return;

        RecordEvent(gameEvent.EventType, gameEvent.Data, gameEvent.Timestamp);
    }

    private void AddActivityLocked(string activityKey, long deltaCredits, DateTimeOffset utc)
    {
        TouchClockLocked(utc);
        _activityCredits[activityKey] = _activityCredits.GetValueOrDefault(activityKey) + deltaCredits;
        _activityEvents[activityKey] = _activityEvents.GetValueOrDefault(activityKey) + 1;
        _totalEvents++;
    }

    private void TouchClockLocked(DateTimeOffset utc)
    {
        if (_startedAtUtc is null || utc < _startedAtUtc.Value)
            _startedAtUtc = utc;
        if (_lastActivityUtc is null || utc > _lastActivityUtc.Value)
            _lastActivityUtc = utc;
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
        _rareMaterialsCollected = 0;
        _totalEvents = 0;
        _refinedTonsByCommodity.Clear();
        _rareMaterials.Clear();
        foreach (string key in ActivityOrder)
        {
            _activityCredits[key] = 0;
            _activityEvents[key] = 0;
        }
    }

    private void LoadFromDisk()
    {
        lock (_syncLock)
            LoadFromDiskLocked(_storagePath);
    }

    private void LoadFromDiskLocked(string path)
    {
        try
        {
            if (!File.Exists(path))
                return;

            string json = File.ReadAllText(path, Encoding.UTF8);
            var list = JsonSerializer.Deserialize<List<SessionLedgerHistoryEntry>>(json, JsonOptions);
            if (list is null)
                return;

            _history.Clear();
            foreach (var entry in list.Where(static e => e is not null).TakeLast(MaxHistorySessions))
                _history.Add(entry);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("SessionLedger", $"Failed loading ledger history: {ex.Message}");
        }
    }

    private string SerializeHistoryLocked() =>
        JsonSerializer.Serialize(_history.TakeLast(MaxHistorySessions).ToList(), JsonOptions);

    private void SaveHistoryJson(string path, string json)
    {
        try
        {
            lock (_ioSync)
                JournalEventHelpers.AtomicWriteUtf8File(path, json);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("SessionLedger", $"Failed saving ledger history: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
    }
}
