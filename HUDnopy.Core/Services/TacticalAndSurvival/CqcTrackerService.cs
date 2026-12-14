// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/TacticalAndSurvival/CqcTrackerService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Dedicated CQC / Arena telemetry tracker consuming Statistics.CQC,
//              Rank/Progress, live LoadGame(CQC) kills/streaks, and ZIP logs.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Tracks Elite Dangerous CQC / Arena career statistics, rank progress toward CQC Elite,
/// live match kill streaks, historical ZIP-backed audits, and optional match/map tags.
/// </summary>
public sealed class CqcTrackerService : ICommanderScopedService, IDisposable
{
    public const string FileName = "cqc-tracker.json";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly string[] CqcRankNames =
    [
        "Helpless",
        "Mostly Helpless",
        "Amateur",
        "Semi Professional",
        "Professional",
        "Champion",
        "Hero",
        "Legend",
        "Elite"
    ];

    private sealed record CqcPersistedState(
        int RankLevel,
        int RankProgressPercent,
        long TotalKills,
        long CreditsEarned,
        long TimePlayedSeconds,
        double KdRatio,
        double WinLossRatio,
        int BestKillStreak,
        int AuditFilesScanned,
        List<CqcManualMatchEntry> RecentMatches);

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Func<string>? _getLanguage;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();

    private readonly List<CqcManualMatchEntry> _recentMatches = new();
    private string _storagePath;
    private int _rankLevel;
    private int _rankProgressPercent;
    private bool _inCqcSessionNow;
    private long _totalKills;
    private long _creditsEarned;
    private long _timePlayedSeconds;
    private double _kdRatio;
    private double _winLossRatio;
    private int _sessionKills;
    private int _sessionDeaths;
    private int _currentKillStreak;
    private int _bestKillStreak;
    private int _auditFilesScanned;
    private int _disposed;

    public event Action? Changed;

    public CqcTrackerService(
        string? storageDirectory,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents,
        Func<string>? getLanguage = null)
    {
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _getLanguage = getLanguage;
        _storagePath = string.IsNullOrWhiteSpace(storageDirectory)
            ? HttpClientHeaderDefaults.GetRoamingDataPath(FileName)
            : Path.Combine(Path.GetFullPath(storageDirectory.Trim()), FileName);

        LoadFromDisk();
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string targetPath = Path.Combine(Path.GetFullPath(commanderDirectory.Trim()), FileName);
        string currentPath;
        lock (_syncLock) currentPath = _storagePath;
        if (string.Equals(currentPath, targetPath, StringComparison.OrdinalIgnoreCase))
            return;

        string? jsonToAdopt = null;
        lock (_ioLock)
        {
            var loaded = File.Exists(targetPath) ? ReadFromDisk(targetPath) : null;
            lock (_syncLock)
            {
                _storagePath = targetPath;
                if (loaded is not null)
                {
                    ApplyPersistedLocked(loaded);
                }
                else if (isInitialAdoption && (_totalKills > 0 || _creditsEarned > 0 || _recentMatches.Count > 0))
                {
                    jsonToAdopt = SerializeLocked();
                }
                else if (!isInitialAdoption)
                {
                    ResetAllLocked();
                }
            }

            if (jsonToAdopt is not null)
            {
                try { JournalEventHelpers.AtomicWriteUtf8File(targetPath, jsonToAdopt); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("CqcTracker", $"Failed adopting state: {ex.Message}"); }
            }
        }

        Changed?.Invoke();
    }

    public CqcTrackerSnapshot AddManualMatch(string modeName, string mapName, int kills, int deaths, bool won)
    {
        string mode = string.IsNullOrWhiteSpace(modeName) ? "Deathmatch" : modeName.Trim();
        string map = string.IsNullOrWhiteSpace(mapName) ? "Unknown Arena" : mapName.Trim();
        var entry = new CqcManualMatchEntry(
            DateTimeOffset.UtcNow,
            mode,
            map,
            Math.Max(0, kills),
            Math.Max(0, deaths),
            won);

        string path;
        string json;
        lock (_syncLock)
        {
            _recentMatches.Insert(0, entry);
            if (_recentMatches.Count > 30)
                _recentMatches.RemoveRange(30, _recentMatches.Count - 30);
            path = _storagePath;
            json = SerializeLocked();
        }

        WriteToDisk(path, json);
        Changed?.Invoke();
        return GetSnapshot();
    }

    public async Task<CqcTrackerSnapshot> AuditHistoricalCqcAsync(string? journalFolderPath, string? commanderFid, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(journalFolderPath))
            return GetSnapshot();

        var refs = JournalArchiverService.EnumerateAllJournals(journalFolderPath);
        string fidNorm = (commanderFid ?? "").Trim();

        int filesScanned = 0;
        int bestRank = -1;
        int latestProgress = -1;
        long bestKills = 0;
        long bestCredits = 0;
        long bestTime = 0;
        double latestKd = 0;
        double latestWl = 0;

        await Task.Run(() =>
        {
            foreach (var jref in refs.OrderBy(static r => r.LastWriteUtc))
            {
                ct.ThrowIfCancellationRequested();
                bool matchFid = string.IsNullOrEmpty(fidNorm);
                if (!matchFid && JournalArchiverService.TryReadJournalHeader(jref, out string headerFid, out _, out _, out _) &&
                    string.Equals(headerFid, fidNorm, StringComparison.OrdinalIgnoreCase))
                {
                    matchFid = true;
                }
                if (!matchFid && string.IsNullOrEmpty(fidNorm))
                    matchFid = true;
                if (!matchFid)
                    continue;

                filesScanned++;
                foreach (string line in JournalArchiverService.ReadJournalLines(jref))
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.IsNullOrWhiteSpace(line) || !line.Contains("CQC", StringComparison.OrdinalIgnoreCase))
                        continue;

                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (root.ValueKind != JsonValueKind.Object)
                            continue;
                        string? evType = JsonElementExtensions.GetStr(root, "event");
                        if (string.Equals(evType, "Rank", StringComparison.OrdinalIgnoreCase) &&
                            root.TryGetProperty("CQC", out var rProp) && rProp.TryGetInt32(out int rk))
                        {
                            bestRank = Math.Max(bestRank, rk);
                        }
                        else if (string.Equals(evType, "Progress", StringComparison.OrdinalIgnoreCase) &&
                                 root.TryGetProperty("CQC", out var pProp) && pProp.TryGetInt32(out int pr))
                        {
                            latestProgress = Math.Clamp(pr, 0, 100);
                        }
                        else if (string.Equals(evType, "Promotion", StringComparison.OrdinalIgnoreCase) &&
                                 root.TryGetProperty("CQC", out var pmProp) && pmProp.TryGetInt32(out int pm))
                        {
                            if (pm > bestRank)
                                latestProgress = 0;
                            bestRank = Math.Max(bestRank, pm);
                        }
                        else if (string.Equals(evType, "Statistics", StringComparison.OrdinalIgnoreCase) &&
                                 root.TryGetProperty("CQC", out var cqcObj) && cqcObj.ValueKind == JsonValueKind.Object)
                        {
                            if (TryReadLong(cqcObj, "CQC_Kills", out long k)) bestKills = Math.Max(bestKills, k);
                            if (TryReadLong(cqcObj, "CQC_Credits_Earned", out long cr)) bestCredits = Math.Max(bestCredits, cr);
                            if (TryReadLong(cqcObj, "CQC_Time_Played", out long tm)) bestTime = Math.Max(bestTime, tm);
                            if (TryReadDouble(cqcObj, "CQC_KD", out double kd)) latestKd = kd;
                            if (TryReadDouble(cqcObj, "CQC_WL", out double wl)) latestWl = wl;
                        }
                    }
                    catch (JsonException)
                    {
                        // Skip malformed historical line
                    }
                }
            }
        }, ct).ConfigureAwait(false);

        string path;
        string json;
        lock (_syncLock)
        {
            _auditFilesScanned = Math.Max(_auditFilesScanned, filesScanned);
            if (bestRank >= 0) _rankLevel = Math.Max(_rankLevel, Math.Clamp(bestRank, 0, CqcRankNames.Length - 1));
            if (latestProgress >= 0) _rankProgressPercent = latestProgress;
            _totalKills = Math.Max(_totalKills, bestKills);
            _creditsEarned = Math.Max(_creditsEarned, bestCredits);
            _timePlayedSeconds = Math.Max(_timePlayedSeconds, bestTime);
            if (latestKd > 0) _kdRatio = latestKd;
            if (latestWl > 0) _winLossRatio = latestWl;
            path = _storagePath;
            json = SerializeLocked();
        }

        WriteToDisk(path, json);
        Changed?.Invoke();
        return GetSnapshot();
    }

    public CqcTrackerSnapshot GetSnapshot(string? language = null)
    {
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        var ops = OperationsTranslations.ForLanguage(lang);

        int rank;
        int prog;
        bool inCqc;
        long kills;
        long credits;
        long timeSec;
        double kd;
        double wl;
        int sKills;
        int sDeaths;
        int curStreak;
        int bestStreak;
        int files;
        List<CqcManualMatchEntry> matches;

        lock (_syncLock)
        {
            rank = _rankLevel;
            prog = _rankProgressPercent;
            inCqc = _inCqcSessionNow;
            kills = _totalKills;
            credits = _creditsEarned;
            timeSec = _timePlayedSeconds;
            kd = _kdRatio;
            wl = _winLossRatio;
            sKills = _sessionKills;
            sDeaths = _sessionDeaths;
            curStreak = _currentKillStreak;
            bestStreak = _bestKillStreak;
            files = _auditFilesScanned;
            matches = _recentMatches.ToList();
        }

        string rankName = CqcRankNames[Math.Clamp(rank, 0, CqcRankNames.Length - 1)];
        string rankProgDisp = $"{rankName} ({prog}%)";
        TimeSpan played = TimeSpan.FromSeconds(Math.Max(0, timeSec));
        string playedDisp = $"{(int)played.TotalHours}h {played.Minutes:D2}m";

        string fmt = ops.TryGetValue("cqcSummaryFmt", out var sf)
            ? sf
            : "{0} · K/D {1:0.00} · W/L {2:0.00} · {3} kills · Streak {4} (Best {5})";
        string summary = string.Format(
            CultureInfo.InvariantCulture,
            fmt,
            rankProgDisp,
            kd,
            wl,
            kills,
            curStreak,
            bestStreak);

        return new CqcTrackerSnapshot(
            RankLevel: rank,
            RankName: rankName,
            RankProgressPercent: prog,
            InCqcSessionNow: inCqc,
            TotalKills: kills,
            CreditsEarned: credits,
            TimePlayedSeconds: timeSec,
            TimePlayedDisplay: playedDisp,
            KdRatio: Math.Round(kd, 2),
            WinLossRatio: Math.Round(wl, 2),
            SessionKills: sKills,
            SessionDeaths: sDeaths,
            CurrentKillStreak: curStreak,
            BestKillStreak: bestStreak,
            AuditFilesScanned: files,
            RankProgressDisplay: rankProgDisp,
            Summary: summary,
            RecentMatches: matches);
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsHistorical || ev.IsReplay || _fileWatcher.IsReplayMode)
            return;

        bool changed = false;
        bool shouldSave = false;
        string? pathToSave = null;
        string? jsonToSave = null;

        switch (ev.EventType)
        {
            case "LoadGame":
            {
                string mode = JsonElementExtensions.GetStr(ev.Data, "GameMode") ?? "";
                lock (_syncLock)
                {
                    bool nextInCqc = string.Equals(mode, "CQC", StringComparison.OrdinalIgnoreCase);
                    if (_inCqcSessionNow != nextInCqc)
                    {
                        _inCqcSessionNow = nextInCqc;
                        if (nextInCqc)
                        {
                            _sessionKills = 0;
                            _sessionDeaths = 0;
                            _currentKillStreak = 0;
                        }
                        changed = true;
                    }
                }
                break;
            }
            case "Rank":
            case "Promotion":
            {
                if (ev.Data.TryGetProperty("CQC", out var rProp) && rProp.TryGetInt32(out int rk))
                {
                    lock (_syncLock)
                    {
                        _rankLevel = Math.Clamp(rk, 0, CqcRankNames.Length - 1);
                        changed = true;
                        shouldSave = true;
                        pathToSave = _storagePath;
                        jsonToSave = SerializeLocked();
                    }
                }
                break;
            }
            case "Progress":
            {
                if (ev.Data.TryGetProperty("CQC", out var pProp) && pProp.TryGetInt32(out int pr))
                {
                    lock (_syncLock)
                    {
                        _rankProgressPercent = Math.Clamp(pr, 0, 100);
                        changed = true;
                        shouldSave = true;
                        pathToSave = _storagePath;
                        jsonToSave = SerializeLocked();
                    }
                }
                break;
            }
            case "Statistics":
            {
                if (ev.Data.TryGetProperty("CQC", out var cqcObj) && cqcObj.ValueKind == JsonValueKind.Object)
                {
                    lock (_syncLock)
                    {
                        if (TryReadLong(cqcObj, "CQC_Kills", out long k)) _totalKills = k;
                        if (TryReadLong(cqcObj, "CQC_Credits_Earned", out long cr)) _creditsEarned = cr;
                        if (TryReadLong(cqcObj, "CQC_Time_Played", out long tm)) _timePlayedSeconds = tm;
                        if (TryReadDouble(cqcObj, "CQC_KD", out double kd)) _kdRatio = kd;
                        if (TryReadDouble(cqcObj, "CQC_WL", out double wl)) _winLossRatio = wl;
                        changed = true;
                        shouldSave = true;
                        pathToSave = _storagePath;
                        jsonToSave = SerializeLocked();
                    }
                }
                break;
            }
            case "PVPKill":
            {
                lock (_syncLock)
                {
                    if (_inCqcSessionNow)
                    {
                        _sessionKills++;
                        _totalKills++;
                        _currentKillStreak++;
                        _bestKillStreak = Math.Max(_bestKillStreak, _currentKillStreak);
                        changed = true;
                        shouldSave = true;
                        pathToSave = _storagePath;
                        jsonToSave = SerializeLocked();
                    }
                }
                break;
            }
            case "Died":
            {
                lock (_syncLock)
                {
                    if (_inCqcSessionNow)
                    {
                        _sessionDeaths++;
                        _currentKillStreak = 0;
                        changed = true;
                    }
                }
                break;
            }
        }

        if (shouldSave && pathToSave is not null && jsonToSave is not null)
            WriteToDisk(pathToSave, jsonToSave);
        if (changed)
            Changed?.Invoke();
    }

    private static bool TryReadLong(JsonElement obj, string prop, out long value)
    {
        value = 0;
        return obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out value);
    }

    private static bool TryReadDouble(JsonElement obj, string prop, out double value)
    {
        value = 0;
        return obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value) && double.IsFinite(value);
    }

    private string SerializeLocked() => JsonSerializer.Serialize(
        new CqcPersistedState(
            _rankLevel,
            _rankProgressPercent,
            _totalKills,
            _creditsEarned,
            _timePlayedSeconds,
            _kdRatio,
            _winLossRatio,
            _bestKillStreak,
            _auditFilesScanned,
            _recentMatches.ToList()),
        JsonOptions);

    private void ApplyPersistedLocked(CqcPersistedState s)
    {
        _rankLevel = Math.Clamp(s.RankLevel, 0, CqcRankNames.Length - 1);
        _rankProgressPercent = Math.Clamp(s.RankProgressPercent, 0, 100);
        _totalKills = Math.Max(0, s.TotalKills);
        _creditsEarned = Math.Max(0, s.CreditsEarned);
        _timePlayedSeconds = Math.Max(0, s.TimePlayedSeconds);
        _kdRatio = Math.Max(0, s.KdRatio);
        _winLossRatio = Math.Max(0, s.WinLossRatio);
        _bestKillStreak = Math.Max(0, s.BestKillStreak);
        _auditFilesScanned = Math.Max(0, s.AuditFilesScanned);
        _recentMatches.Clear();
        if (s.RecentMatches is not null)
            _recentMatches.AddRange(s.RecentMatches.Take(30));
    }

    private void ResetAllLocked()
    {
        _rankLevel = 0;
        _rankProgressPercent = 0;
        _inCqcSessionNow = false;
        _totalKills = 0;
        _creditsEarned = 0;
        _timePlayedSeconds = 0;
        _kdRatio = 0;
        _winLossRatio = 0;
        _sessionKills = 0;
        _sessionDeaths = 0;
        _currentKillStreak = 0;
        _bestKillStreak = 0;
        _auditFilesScanned = 0;
        _recentMatches.Clear();
    }

    private void LoadFromDisk()
    {
        string path;
        lock (_syncLock) path = _storagePath;
        var loaded = ReadFromDisk(path);
        if (loaded is null) return;
        lock (_syncLock) ApplyPersistedLocked(loaded);
    }

    private CqcPersistedState? ReadFromDisk(string path)
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(path)) return null;
                return JsonSerializer.Deserialize<CqcPersistedState>(File.ReadAllText(path), JsonOptions);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("CqcTracker", $"Failed reading '{path}': {ex.Message}");
                return null;
            }
        }
    }

    private void WriteToDisk(string path, string json)
    {
        lock (_ioLock)
        {
            try { JournalEventHelpers.AtomicWriteUtf8File(path, json); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("CqcTracker", $"Failed saving '{path}': {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
    }
}
