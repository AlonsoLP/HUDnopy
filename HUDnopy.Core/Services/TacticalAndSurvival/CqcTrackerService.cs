// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/TacticalAndSurvival/CqcTrackerService.cs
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
    private const long MaxFileBytes = 2L * 1024 * 1024;
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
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
    private sealed record CachedCqcSnapshot(
        long Version,
        string Lang,
        bool HideCredits,
        CqcTrackerSnapshot Snapshot);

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
    private long _commanderGeneration;
    private long _stateVersion;
    private CachedCqcSnapshot? _cachedSnapshot;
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
        lock (_syncLock)
        {
            if (string.Equals(_storagePath, targetPath, PathComparison))
                return;
        }

        lock (_ioLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            bool exists = File.Exists(targetPath);
            var loaded = exists ? ReadFromDiskLocked(targetPath) : null;
            string? jsonToAdopt = null;
            lock (_syncLock)
            {
                if (string.Equals(_storagePath, targetPath, PathComparison))
                    return;

                _storagePath = targetPath;
                _commanderGeneration++;
                if (!isInitialAdoption)
                {
                    _inCqcSessionNow = false;
                    _sessionKills = 0;
                    _sessionDeaths = 0;
                    _currentKillStreak = 0;
                }
                if (loaded is not null)
                {
                    ApplyPersistedLocked(loaded);
                }
                else if (isInitialAdoption && !exists)
                {
                    if (_totalKills > 0 || _creditsEarned > 0 || _recentMatches.Count > 0)
                        jsonToAdopt = SerializeLocked();
                }
                else
                {
                    ResetAllLocked();
                }
                Interlocked.Increment(ref _stateVersion);
            }

            if (jsonToAdopt is not null)
            {
                try { JournalEventHelpers.AtomicWriteUtf8File(targetPath, jsonToAdopt); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("CqcTracker", $"Failed adopting state: {ex.Message}"); }
            }
        }

        PublishChanged();
    }

    public CqcTrackerSnapshot AddManualMatch(string modeName, string mapName, int kills, int deaths, bool won)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return GetSnapshot();

        string mode = string.IsNullOrWhiteSpace(modeName) ? "Deathmatch" : modeName.Trim();
        string map = string.IsNullOrWhiteSpace(mapName) ? "Unknown Arena" : mapName.Trim();
        var entry = new CqcManualMatchEntry(
            DateTimeOffset.UtcNow,
            mode,
            map,
            Math.Max(0, kills),
            Math.Max(0, deaths),
            won);

        lock (_ioLock)
        {
            string path;
            string json;
            lock (_syncLock)
            {
                _recentMatches.Insert(0, entry);
                if (_recentMatches.Count > 30)
                    _recentMatches.RemoveRange(30, _recentMatches.Count - 30);
                Interlocked.Increment(ref _stateVersion);
                path = _storagePath;
                json = SerializeLocked();
            }
            WriteToDiskLocked(path, json);
        }

        PublishChanged();
        return GetSnapshot();
    }

    public async Task<CqcTrackerSnapshot> AuditHistoricalCqcAsync(string? journalFolderPath, string? commanderFid, CancellationToken ct = default, int maxFiles = 500)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(journalFolderPath))
            return GetSnapshot();

        long gen;
        string expectedPath;
        lock (_syncLock)
        {
            gen = _commanderGeneration;
            expectedPath = _storagePath;
        }

        string fidNorm = CommanderProfileService.SanitizeFid(commanderFid ?? "");
        int cappedMaxFiles = Math.Clamp(maxFiles, 1, 1000);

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
            var refs = JournalArchiverService.EnumerateAllJournals(journalFolderPath, includeArchives: true)
                .Take(cappedMaxFiles)
                .OrderBy(static r => r.LastWriteUtc)
                .ThenBy(static r => r.FileName, Comparer<string>.Create(EliteFileWatcherService.CompareJournalFileRecency))
                .ToList();

            var sessionFids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

            foreach (var jref in refs)
            {
                ct.ThrowIfCancellationRequested();
                string sessionPrefix = JournalArchiverService.GetJournalSessionPrefix(jref.FileName);
                bool fidChecked = string.IsNullOrEmpty(fidNorm);
                bool fidMatches = fidChecked;
                bool counted = false;

                if (!fidChecked && sessionFids.TryGetValue(sessionPrefix, out string? inheritedFid))
                {
                    fidChecked = true;
                    fidMatches = string.Equals(inheritedFid, fidNorm, StringComparison.OrdinalIgnoreCase);
                    if (!fidMatches)
                        continue;
                }

                try
                {
                    foreach (string line in JournalArchiverService.ReadJournalLines(jref, ct))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (string.IsNullOrWhiteSpace(line))
                            continue;

                        bool hasFidMarker = !fidChecked &&
                                            (line.Contains("\"Commander\"", StringComparison.Ordinal) ||
                                             line.Contains("\"LoadGame\"", StringComparison.Ordinal));
                        bool hasCqc = line.Contains("CQC", StringComparison.OrdinalIgnoreCase);
                        if (!hasFidMarker && !hasCqc)
                            continue;

                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            var root = doc.RootElement;
                            if (root.ValueKind != JsonValueKind.Object)
                                continue;
                            string? evType = JsonElementExtensions.GetStr(root, "event");

                            if (string.Equals(evType, "Commander", StringComparison.OrdinalIgnoreCase) ||
                                string.Equals(evType, "LoadGame", StringComparison.OrdinalIgnoreCase))
                            {
                                string rawFid = JsonElementExtensions.GetStr(root, "FID") ?? "";
                                string norm = CommanderProfileService.SanitizeFid(rawFid);
                                if (!string.IsNullOrEmpty(norm))
                                {
                                    sessionFids[sessionPrefix] = norm;
                                    if (!string.IsNullOrEmpty(fidNorm))
                                    {
                                        fidChecked = true;
                                        fidMatches = string.Equals(norm, fidNorm, StringComparison.OrdinalIgnoreCase);
                                        if (!fidMatches)
                                            break;
                                    }
                                }
                                continue;
                            }

                            if (!string.IsNullOrEmpty(fidNorm) && !fidMatches)
                                continue;

                            if (!counted)
                            {
                                filesScanned++;
                                counted = true;
                            }

                            if (string.Equals(evType, "Rank", StringComparison.OrdinalIgnoreCase) &&
                                root.TryGetProperty("CQC", out var rProp) && rProp.ValueKind == JsonValueKind.Number && rProp.TryGetInt32(out int rk))
                            {
                                bestRank = Math.Max(bestRank, rk);
                            }
                            else if (string.Equals(evType, "Progress", StringComparison.OrdinalIgnoreCase) &&
                                     root.TryGetProperty("CQC", out var pProp) && pProp.ValueKind == JsonValueKind.Number && pProp.TryGetInt32(out int pr))
                            {
                                latestProgress = Math.Clamp(pr, 0, 100);
                            }
                            else if (string.Equals(evType, "Promotion", StringComparison.OrdinalIgnoreCase) &&
                                     root.TryGetProperty("CQC", out var pmProp) && pmProp.ValueKind == JsonValueKind.Number && pmProp.TryGetInt32(out int pm))
                            {
                                if (pm > bestRank)
                                    latestProgress = 0;
                                bestRank = Math.Max(bestRank, pm);
                            }
                            else if (string.Equals(evType, "Statistics", StringComparison.OrdinalIgnoreCase) &&
                                     root.TryGetProperty("CQC", out var cqcObj) && cqcObj.ValueKind == JsonValueKind.Object)
                            {
                                if (JsonElementExtensions.GetLong(cqcObj, "CQC_Kills") is long k && k >= 0) bestKills = Math.Max(bestKills, k);
                                if (JsonElementExtensions.GetLong(cqcObj, "CQC_Credits_Earned") is long cr && cr >= 0) bestCredits = Math.Max(bestCredits, cr);
                                if (JsonElementExtensions.GetLong(cqcObj, "CQC_Time_Played") is long tm && tm >= 0) bestTime = Math.Max(bestTime, Math.Clamp(tm, 0L, (long)TimeSpan.MaxValue.TotalSeconds - 1L));
                                if (JsonElementExtensions.GetDouble(cqcObj, "CQC_KD") is double kd && double.IsFinite(kd) && kd >= 0) latestKd = kd;
                                if (JsonElementExtensions.GetDouble(cqcObj, "CQC_WL") is double wl && double.IsFinite(wl) && wl >= 0) latestWl = wl;
                            }
                        }
                        catch (JsonException)
                        {
                            // Skip malformed historical line
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppDiagnosticsLogger.Warn("CqcTracker", $"Skipped unreadable journal '{jref.FileName}': {ex.Message}");
                }
            }
        }, ct).ConfigureAwait(false);

        bool committed = false;
        lock (_ioLock)
        {
            string path;
            string json;
            lock (_syncLock)
            {
                if (gen != _commanderGeneration || !string.Equals(_storagePath, expectedPath, PathComparison) || Volatile.Read(ref _disposed) != 0)
                    return GetSnapshot();

                _auditFilesScanned = Math.Max(_auditFilesScanned, filesScanned);
                if (bestRank >= 0) _rankLevel = Math.Max(_rankLevel, Math.Clamp(bestRank, 0, CqcRankNames.Length - 1));
                if (latestProgress >= 0) _rankProgressPercent = latestProgress;
                _totalKills = Math.Max(_totalKills, bestKills);
                _creditsEarned = Math.Max(_creditsEarned, bestCredits);
                _timePlayedSeconds = Math.Max(_timePlayedSeconds, bestTime);
                if (latestKd > 0) _kdRatio = latestKd;
                if (latestWl > 0) _winLossRatio = latestWl;
                Interlocked.Increment(ref _stateVersion);
                path = _storagePath;
                json = SerializeLocked();
                committed = true;
            }
            WriteToDiskLocked(path, json);
        }

        if (committed)
            PublishChanged();
        return GetSnapshot();
    }

    public CqcTrackerSnapshot GetSnapshot(string? language = null, bool hideCredits = false)
    {
        string lang = !string.IsNullOrWhiteSpace(language) ? language : (_getLanguage?.Invoke() ?? "en-GB");
        long curVer = Volatile.Read(ref _stateVersion);
        var cached = Volatile.Read(ref _cachedSnapshot);
        if (cached is not null &&
            cached.Version == curVer &&
            cached.HideCredits == hideCredits &&
            string.Equals(cached.Lang, lang, StringComparison.Ordinal))
        {
            return cached.Snapshot;
        }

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
        long lockedVer;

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
            lockedVer = Volatile.Read(ref _stateVersion);
        }

        string rankName = CqcRankNames[Math.Clamp(rank, 0, CqcRankNames.Length - 1)];
        string rankProgDisp = string.Create(CultureInfo.InvariantCulture, $"{rankName} ({prog}%)");
        long clampedSec = Math.Clamp(timeSec, 0L, (long)TimeSpan.MaxValue.TotalSeconds - 1L);
        TimeSpan played = TimeSpan.FromSeconds(clampedSec);
        string playedDisp = string.Create(CultureInfo.InvariantCulture, $"{(int)played.TotalHours}h {played.Minutes:D2}m");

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

        var snap = new CqcTrackerSnapshot(
            RankLevel: rank,
            RankName: rankName,
            RankProgressPercent: prog,
            InCqcSessionNow: inCqc,
            TotalKills: kills,
            CreditsEarned: hideCredits ? 0 : credits,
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
        Volatile.Write(ref _cachedSnapshot, new CachedCqcSnapshot(lockedVer, lang, hideCredits, snap));
        return snap;
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsReplay || _fileWatcher.IsReplayMode || ev.Data.ValueKind != JsonValueKind.Object)
            return;

        if (ev.IsHistorical)
        {
            if (string.Equals(ev.EventType, "LoadGame", StringComparison.OrdinalIgnoreCase))
            {
                string mode = JsonElementExtensions.GetStr(ev.Data, "GameMode") ?? "";
                lock (_syncLock)
                {
                    bool nextInCqc = string.Equals(mode, "CQC", StringComparison.OrdinalIgnoreCase);
                    if (_inCqcSessionNow != nextInCqc)
                    {
                        _inCqcSessionNow = nextInCqc;
                        Interlocked.Increment(ref _stateVersion);
                    }
                }
            }
            return;
        }

        bool changed = false;
        bool shouldSave = false;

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
                        Interlocked.Increment(ref _stateVersion);
                        changed = true;
                    }
                }
                break;
            }
            case "Rank":
            case "Promotion":
            {
                if (ev.Data.TryGetProperty("CQC", out var rProp) && rProp.ValueKind == JsonValueKind.Number && rProp.TryGetInt32(out int rk))
                {
                    lock (_syncLock)
                    {
                        int clampedRank = Math.Clamp(rk, 0, CqcRankNames.Length - 1);
                        if (string.Equals(ev.EventType, "Promotion", StringComparison.OrdinalIgnoreCase) && clampedRank > _rankLevel)
                            _rankProgressPercent = 0;
                        _rankLevel = clampedRank;
                        Interlocked.Increment(ref _stateVersion);
                        changed = true;
                        shouldSave = true;
                    }
                }
                break;
            }
            case "Progress":
            {
                if (ev.Data.TryGetProperty("CQC", out var pProp) && pProp.ValueKind == JsonValueKind.Number && pProp.TryGetInt32(out int pr))
                {
                    lock (_syncLock)
                    {
                        _rankProgressPercent = Math.Clamp(pr, 0, 100);
                        Interlocked.Increment(ref _stateVersion);
                        changed = true;
                        shouldSave = true;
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
                        if (JsonElementExtensions.GetLong(cqcObj, "CQC_Kills") is long k) _totalKills = Math.Max(0, k);
                        if (JsonElementExtensions.GetLong(cqcObj, "CQC_Credits_Earned") is long cr) _creditsEarned = Math.Max(0, cr);
                        if (JsonElementExtensions.GetLong(cqcObj, "CQC_Time_Played") is long tm) _timePlayedSeconds = Math.Clamp(tm, 0L, (long)TimeSpan.MaxValue.TotalSeconds - 1L);
                        if (JsonElementExtensions.GetDouble(cqcObj, "CQC_KD") is double kd && double.IsFinite(kd)) _kdRatio = Math.Max(0, kd);
                        if (JsonElementExtensions.GetDouble(cqcObj, "CQC_WL") is double wl && double.IsFinite(wl)) _winLossRatio = Math.Max(0, wl);
                        Interlocked.Increment(ref _stateVersion);
                        changed = true;
                        shouldSave = true;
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
                        Interlocked.Increment(ref _stateVersion);
                        changed = true;
                        shouldSave = true;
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
                        Interlocked.Increment(ref _stateVersion);
                        changed = true;
                    }
                }
                break;
            }
        }

        if (shouldSave)
            SaveCurrentState();
        if (changed)
            PublishChanged();
    }

    private void SaveCurrentState()
    {
        lock (_ioLock)
        {
            string path;
            string json;
            lock (_syncLock)
            {
                path = _storagePath;
                json = SerializeLocked();
            }
            WriteToDiskLocked(path, json);
        }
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
        _timePlayedSeconds = Math.Clamp(s.TimePlayedSeconds, 0L, (long)TimeSpan.MaxValue.TotalSeconds - 1L);
        _kdRatio = double.IsFinite(s.KdRatio) ? Math.Max(0, s.KdRatio) : 0;
        _winLossRatio = double.IsFinite(s.WinLossRatio) ? Math.Max(0, s.WinLossRatio) : 0;
        _bestKillStreak = Math.Max(0, s.BestKillStreak);
        _auditFilesScanned = Math.Max(0, s.AuditFilesScanned);
        _recentMatches.Clear();
        if (s.RecentMatches is not null)
        {
            foreach (var m in s.RecentMatches)
            {
                if (m is null || _recentMatches.Count >= 30)
                    continue;
                _recentMatches.Add(new CqcManualMatchEntry(
                    m.TimestampUtc == default ? DateTimeOffset.UtcNow : m.TimestampUtc.ToUniversalTime(),
                    string.IsNullOrWhiteSpace(m.ModeName) ? "Deathmatch" : m.ModeName.Trim(),
                    string.IsNullOrWhiteSpace(m.MapName) ? "Unknown Arena" : m.MapName.Trim(),
                    Math.Max(0, m.Kills),
                    Math.Max(0, m.Deaths),
                    m.Won));
            }
        }
        Interlocked.Increment(ref _stateVersion);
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
        lock (_ioLock)
        {
            string path;
            lock (_syncLock) path = _storagePath;
            var loaded = ReadFromDiskLocked(path);
            if (loaded is null) return;
            lock (_syncLock) ApplyPersistedLocked(loaded);
        }
    }

    private static CqcPersistedState? ReadFromDiskLocked(string path)
    {
        try
        {
            if (!File.Exists(path) || JournalEventHelpers.HasReparsePointInPath(path)) return null;
            var info = new FileInfo(path);
            if (info.Length <= 0 || info.Length > MaxFileBytes) return null;
            return JsonSerializer.Deserialize<CqcPersistedState>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("CqcTracker", $"Failed reading '{path}': {ex.Message}");
            return null;
        }
    }

    private static void WriteToDiskLocked(string path, string json)
    {
        try { JournalEventHelpers.AtomicWriteUtf8File(path, json); }
        catch (Exception ex) { AppDiagnosticsLogger.Warn("CqcTracker", $"Failed saving '{path}': {ex.Message}"); }
    }

    private void PublishChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(Changed))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("CqcTracker", $"Changed subscriber failed: {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
    }
}
