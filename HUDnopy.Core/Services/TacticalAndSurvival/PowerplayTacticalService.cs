// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/TacticalAndSurvival/PowerplayTacticalService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Tracks Powerplay 2.0 rank progression, merits/hour, weekly cycle
//              tallies, system reinforcement/undermining/acquisition status, and
//              system-specific tactical activity recommendations from Journal logs.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Offline Powerplay 2.0 tactical assistant driven purely by Elite Dangerous Journal events.
/// </summary>
public sealed class PowerplayTacticalService : IDisposable
{
    private static readonly FrozenSet<string> TrackedJournalEvents = new[]
    {
        "Powerplay", "PowerplayJoin", "PowerplayLeave", "PowerplayDefect",
        "PowerplayRank", "PowerplayMerits", "Location", "FSDJump", "CarrierJump"
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly GameEventHub _gameEvents;
    private readonly EliteFileWatcherService? _fileWatcher;
    private readonly Func<string>? _getLanguage;
    private readonly Lock _syncLock = new();

    private PowerplayTacticalSnapshot _current = PowerplayTacticalSnapshot.Empty;
    private string _pledgedPower = "";
    private int _rank;
    private long _totalMerits;
    private int _timePledgedSeconds;
    private long _sessionMerits;
    private DateTimeOffset? _sessionStartedUtc;
    private long _weeklyCycleMerits;
    private DateTimeOffset _activeCycleStartUtc;
    private DateTimeOffset _activeCycleEndUtc;
    private string _currentEconomy = "";
    private PowerplaySystemStatus _currentSystem = PowerplaySystemStatus.Empty;
    private int _disposed;

    public PowerplayTacticalSnapshot Current => Volatile.Read(ref _current);

    /// <summary>
    /// Raised outside internal locks whenever the Powerplay tactical snapshot changes.
    /// </summary>
    public event Action<PowerplayTacticalSnapshot>? SnapshotUpdated;

    public PowerplayTacticalService(GameEventHub gameEvents, EliteFileWatcherService? fileWatcher = null, Func<string>? getLanguage = null)
    {
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _fileWatcher = fileWatcher;
        _getLanguage = getLanguage;
        (_activeCycleStartUtc, _activeCycleEndUtc) = GetWeeklyCycleBoundsUtc(DateTimeOffset.UtcNow);
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    private string GetLanguage()
    {
        try
        {
            string? val = _getLanguage?.Invoke();
            return string.IsNullOrWhiteSpace(val) ? "en-GB" : val;
        }
        catch
        {
            return "en-GB";
        }
    }

    public void RefreshForLanguage()
    {
        PowerplayTacticalSnapshot snap;
        lock (_syncLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            snap = BuildSnapshotLocked(DateTimeOffset.UtcNow);
            Volatile.Write(ref _current, snap);
        }
        PublishSnapshot(snap);
    }

    /// <summary>
    /// Computes the Powerplay weekly cycle window (Thursday 07:00 UTC to next Thursday 07:00 UTC).
    /// </summary>
    public static (DateTimeOffset CycleStartUtc, DateTimeOffset CycleEndUtc) GetWeeklyCycleBoundsUtc(DateTimeOffset utcNow)
    {
        DateTimeOffset utc = utcNow.ToUniversalTime();
        DateTimeOffset sameDayReset = new(utc.Year, utc.Month, utc.Day, 7, 0, 0, TimeSpan.Zero);
        int daysSinceThursday = ((int)utc.DayOfWeek - (int)DayOfWeek.Thursday + 7) % 7;
        DateTimeOffset cycleStart = (sameDayReset - DateTimeOffset.MinValue) <= TimeSpan.FromDays(daysSinceThursday)
            ? DateTimeOffset.MinValue
            : sameDayReset.AddDays(-daysSinceThursday);
        if (utc < cycleStart)
        {
            cycleStart = (cycleStart - DateTimeOffset.MinValue) <= TimeSpan.FromDays(7)
                ? DateTimeOffset.MinValue
                : cycleStart.AddDays(-7);
        }
        DateTimeOffset cycleEnd = (DateTimeOffset.MaxValue - cycleStart) <= TimeSpan.FromDays(7)
            ? DateTimeOffset.MaxValue
            : cycleStart.AddDays(7);
        return (cycleStart, cycleEnd);
    }

    /// <summary>
    /// Returns the cumulative merit threshold required to reach the specified Powerplay 2.0 rank.
    /// </summary>
    public static long ThresholdForRank(int rank) => rank switch
    {
        <= 1 => 0,
        2 => 2_000,
        3 => 5_000,
        4 => 9_000,
        5 => 15_000,
        _ => 15_000L + (rank - 5L) * 8_000L
    };

    /// <summary>
    /// Derives rank progression metrics from the commander's rank and cumulative total merits.
    /// </summary>
    public static (int EffectiveRank, long NextRankMerits, long MeritsToNextRank, double ProgressPercent)
        ComputeRankProgression(int currentRank, long totalMerits)
    {
        long clampedMerits = Math.Max(0, totalMerits);
        int derivedRank = DeriveRankFromMerits(clampedMerits);
        int effectiveRank = currentRank <= 0 && clampedMerits == 0
            ? 0
            : Math.Max(1, Math.Max(currentRank, derivedRank));

        int nextRank = effectiveRank <= 0 ? 2 : (effectiveRank == int.MaxValue ? int.MaxValue : effectiveRank + 1);
        long floorMerits = ThresholdForRank(Math.Max(1, effectiveRank));
        long nextRankMerits = effectiveRank == int.MaxValue ? clampedMerits : ThresholdForRank(nextRank);
        long meritsToNext = Math.Max(0, nextRankMerits - clampedMerits);
        long tierSpan = Math.Max(1, nextRankMerits - floorMerits);
        double progressPct = Math.Clamp(Math.Round((clampedMerits - floorMerits) * 100.0 / tierSpan, 1), 0.0, 100.0);

        return (effectiveRank, nextRankMerits, meritsToNext, progressPct);
    }

    private static int DeriveRankFromMerits(long totalMerits)
    {
        if (totalMerits < 2_000)
            return 1;
        if (totalMerits < 5_000)
            return 2;
        if (totalMerits < 9_000)
            return 3;
        if (totalMerits < 15_000)
            return 4;
        long tiersAbove5 = Math.Clamp((totalMerits - 15_000L) / 8_000L, 0L, int.MaxValue - 10);
        return 5 + (int)tiersAbove5;
    }

    /// <summary>
    /// Classifies the current star system's tactical role relative to the commander's pledged power.
    /// </summary>
    public static string ClassifyTacticalRole(string? pledgedPower, string? controllingPower, string? powerplayState)
    {
        string pledged = (pledgedPower ?? "").Trim();
        if (string.IsNullOrWhiteSpace(pledged))
            return "neutral";

        string controlling = (controllingPower ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(controlling))
        {
            return string.Equals(pledged, controlling, StringComparison.OrdinalIgnoreCase)
                ? "reinforce"
                : "undermine";
        }

        string state = (powerplayState ?? "").Trim();
        if (!string.IsNullOrWhiteSpace(state) &&
            (state.Contains("Unoccupied", StringComparison.OrdinalIgnoreCase) ||
             state.Contains("Contested", StringComparison.OrdinalIgnoreCase) ||
             state.Contains("Expansion", StringComparison.OrdinalIgnoreCase) ||
             state.Contains("Prepared", StringComparison.OrdinalIgnoreCase)))
        {
            return "acquire";
        }

        return "neutral";
    }

    /// <summary>
    /// Builds deterministic Powerplay 2.0 activity recommendations for the active system context.
    /// </summary>
    public static IReadOnlyList<PowerplayActivitySuggestion> BuildActivitySuggestions(
        PowerplaySystemStatus sys,
        string? pledgedPower,
        string? economy = null,
        string? language = null)
    {
        var ops = OperationsTranslations.ForLanguage(string.IsNullOrWhiteSpace(language) ? "en-GB" : language);
        if (string.IsNullOrWhiteSpace(pledgedPower))
        {
            return
            [
                new PowerplayActivitySuggestion(
                    ops["ppSugPledgeTitle"],
                    ops["ppCatSetup"],
                    ops["ppPriorityHigh"],
                    ops["ppSugPledgeDesc"])
            ];
        }

        string role = string.IsNullOrWhiteSpace(sys.TacticalRole) ? "neutral" : sys.TacticalRole;
        bool isMiningEconomy = !string.IsNullOrWhiteSpace(economy) &&
            (economy.Contains("Extraction", StringComparison.OrdinalIgnoreCase) ||
             economy.Contains("Refinery", StringComparison.OrdinalIgnoreCase) ||
             economy.Contains("Industrial", StringComparison.OrdinalIgnoreCase));

        return role switch
        {
            "reinforce" =>
            [
                new PowerplayActivitySuggestion(
                    ops["ppSugMineTitle"],
                    ops["ppCatMiningEconomy"],
                    isMiningEconomy ? ops["ppPriorityHigh"] : ops["ppPriorityMedium"],
                    isMiningEconomy ? ops["ppSugMineDescHigh"] : ops["ppSugMineDescStd"]),
                new PowerplayActivitySuggestion(
                    ops["ppSugExploreTitle"],
                    ops["ppCatScience"],
                    ops["ppPriorityHigh"],
                    ops["ppSugExploreDesc"]),
                new PowerplayActivitySuggestion(
                    ops["ppSugPodsTitle"],
                    ops["ppCatSalvage"],
                    ops["ppPriorityMedium"],
                    ops["ppSugPodsDesc"]),
                new PowerplayActivitySuggestion(
                    ops["ppSugHaulTitle"],
                    ops["ppCatLogistics"],
                    ops["ppPriorityMedium"],
                    ops["ppSugHaulDesc"])
            ],
            "undermine" =>
            [
                new PowerplayActivitySuggestion(
                    ops["ppSugHoloTitle"],
                    ops["ppCatCovertOps"],
                    ops["ppPriorityHigh"],
                    ops["ppSugHoloDesc"]),
                new PowerplayActivitySuggestion(
                    ops["ppSugDataLinksTitle"],
                    ops["ppCatReconOdyssey"],
                    ops["ppPriorityHigh"],
                    ops["ppSugDataLinksDesc"]),
                new PowerplayActivitySuggestion(
                    ops["ppSugHuntAgentsTitle"],
                    ops["ppCatCombat"],
                    ops["ppPriorityHigh"],
                    string.Format(CultureInfo.InvariantCulture, ops["ppSugHuntAgentsDescFmt"], sys.ControllingPower)),
                new PowerplayActivitySuggestion(
                    ops["ppSugConvoysTitle"],
                    ops["ppCatSabotage"],
                    ops["ppPriorityMedium"],
                    ops["ppSugConvoysDesc"])
            ],
            "acquire" =>
            [
                new PowerplayActivitySuggestion(
                    ops["ppSugTradeTitle"],
                    ops["ppCatTrade"],
                    ops["ppPriorityHigh"],
                    ops["ppSugTradeDesc"]),
                new PowerplayActivitySuggestion(
                    ops["ppSugSignalsTitle"],
                    ops["ppCatSalvage"],
                    ops["ppPriorityHigh"],
                    ops["ppSugSignalsDesc"]),
                new PowerplayActivitySuggestion(
                    ops["ppSugBountyTitle"],
                    ops["ppCatCombat"],
                    ops["ppPriorityMedium"],
                    ops["ppSugBountyDesc"]),
                new PowerplayActivitySuggestion(
                    ops["ppSugScansTitle"],
                    ops["ppCatScience"],
                    ops["ppPriorityMedium"],
                    ops["ppSugScansDesc"])
            ],
            _ =>
            [
                new PowerplayActivitySuggestion(
                    ops["ppSugMoveSphereTitle"],
                    ops["ppCatNavigation"],
                    ops["ppPriorityMedium"],
                    ops["ppSugMoveSphereDesc"]),
                new PowerplayActivitySuggestion(
                    ops["ppSugPrepSalvageTitle"],
                    ops["ppCatPreparation"],
                    ops["ppPriorityLow"],
                    ops["ppSugPrepSalvageDesc"])
            ]
        };
    }

    public PowerplayTacticalSnapshot GetSnapshot(bool hideLocation)
    {
        var snap = Volatile.Read(ref _current);
        if (!hideLocation || string.IsNullOrWhiteSpace(snap.CurrentSystem.SystemName))
            return snap;
        return snap with
        {
            CurrentSystem = snap.CurrentSystem with { SystemName = StreamerPrivacyService.RedactedTag }
        };
    }

    /// <summary>
    /// Clears commander-specific Powerplay progression when switching active commander profile.
    /// </summary>
    public void ResetForCommanderSwitch()
    {
        PowerplayTacticalSnapshot snapshot;
        lock (_syncLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            _pledgedPower = "";
            _rank = 0;
            _totalMerits = 0;
            _timePledgedSeconds = 0;
            _sessionMerits = 0;
            _sessionStartedUtc = null;
            _weeklyCycleMerits = 0;
            _currentEconomy = "";
            _currentSystem = PowerplaySystemStatus.Empty;
            snapshot = BuildSnapshotLocked(DateTimeOffset.UtcNow);
            Volatile.Write(ref _current, snapshot);
        }
        PublishSnapshot(snapshot);
    }

    public string BuildCopilotContextSummary()
    {
        var s = Current;
        if (string.IsNullOrWhiteSpace(s.PledgedPower))
            return "";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Powerplay 2.0: pledged={s.PledgedPower}, rank={s.Rank}, totalMerits={s.TotalMerits}, toNextRank={s.MeritsToNextRank} ({s.RankProgressPercent:0.#}%), sessionMerits={s.SessionMerits} ({s.MeritsPerHour:0}/h), weeklyCycleMerits={s.WeeklyCycleMerits}, systemRole={s.CurrentSystem.TacticalRole} ({s.CurrentSystem.ControllingPower} {s.CurrentSystem.PowerplayState})");
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || gameEvent.IsReplay || (_fileWatcher?.IsReplayMode ?? false))
            return;

        if (!TrackedJournalEvents.Contains(gameEvent.EventType))
            return;

        bool changed = false;
        PowerplayTacticalSnapshot? updated = null;
        DateTimeOffset evtUtc = gameEvent.Timestamp == default ? DateTimeOffset.UtcNow : gameEvent.Timestamp.ToUniversalTime();
        var data = gameEvent.Data;

        lock (_syncLock)
        {
            EnsureActiveCycleLocked(evtUtc);

            switch (gameEvent.EventType)
            {
                case "Powerplay":
                    {
                        string power = JsonElementExtensions.GetStr(data, "Power") ?? "";
                        if (!string.IsNullOrWhiteSpace(power))
                            _pledgedPower = power;
                        int? rank = JsonElementExtensions.GetInt(data, "Rank");
                        if (rank.HasValue && rank.Value >= 0)
                            _rank = rank.Value;
                        long? merits = JsonElementExtensions.GetLong(data, "Merits");
                        if (merits.HasValue && merits.Value >= 0)
                            _totalMerits = merits.Value;
                        int? timePledged = JsonElementExtensions.GetInt(data, "TimePledged");
                        if (timePledged.HasValue && timePledged.Value >= 0)
                            _timePledgedSeconds = timePledged.Value;
                        changed = true;
                        break;
                    }
                case "PowerplayJoin":
                    {
                        _pledgedPower = JsonElementExtensions.GetStr(data, "Power") ?? _pledgedPower;
                        _rank = 1;
                        _totalMerits = 0;
                        _sessionMerits = 0;
                        _sessionStartedUtc = null;
                        _weeklyCycleMerits = 0;
                        changed = true;
                        break;
                    }
                case "PowerplayLeave":
                    {
                        _pledgedPower = "";
                        _rank = 0;
                        _totalMerits = 0;
                        _timePledgedSeconds = 0;
                        _sessionMerits = 0;
                        _weeklyCycleMerits = 0;
                        _sessionStartedUtc = null;
                        changed = true;
                        break;
                    }
                case "PowerplayDefect":
                    {
                        string toPower = JsonElementExtensions.GetStr(data, "ToPower") ?? "";
                        if (!string.IsNullOrWhiteSpace(toPower))
                            _pledgedPower = toPower;
                        _rank = Math.Max(0, JsonElementExtensions.GetInt(data, "Rank") ?? 1);
                        _totalMerits = Math.Max(0, JsonElementExtensions.GetLong(data, "Merits") ?? 0);
                        _timePledgedSeconds = 0;
                        _sessionMerits = 0;
                        _weeklyCycleMerits = 0;
                        _sessionStartedUtc = null;
                        changed = true;
                        break;
                    }
                case "PowerplayRank":
                    {
                        int? rank = JsonElementExtensions.GetInt(data, "Rank");
                        if (rank.HasValue && rank.Value >= 0)
                        {
                            _rank = rank.Value;
                            changed = true;
                        }
                        break;
                    }
                case "PowerplayMerits":
                    {
                        string power = JsonElementExtensions.GetStr(data, "Power") ?? "";
                        if (string.IsNullOrWhiteSpace(_pledgedPower) && !string.IsNullOrWhiteSpace(power))
                            _pledgedPower = power;

                        long gained = Math.Max(0, JsonElementExtensions.GetLong(data, "MeritsGained") ?? 0);
                        long? total = JsonElementExtensions.GetLong(data, "TotalMerits");
                        if (total.HasValue && total.Value >= 0)
                            _totalMerits = total.Value;
                        else
                            _totalMerits = JournalEventHelpers.SaturatingAdd(_totalMerits, gained, 0, 0);

                        if (gained > 0 && evtUtc >= _activeCycleStartUtc && evtUtc < _activeCycleEndUtc)
                            _weeklyCycleMerits = JournalEventHelpers.SaturatingAdd(_weeklyCycleMerits, gained, 0, 0);

                        if (gained > 0 && !gameEvent.IsHistorical)
                        {
                            _sessionStartedUtc ??= evtUtc;
                            _sessionMerits = JournalEventHelpers.SaturatingAdd(_sessionMerits, gained, 0, 0);
                        }
                        changed = true;
                        break;
                    }
                case "Location":
                case "FSDJump":
                case "CarrierJump":
                    {
                        string sysName = JsonElementExtensions.GetStr(data, "StarSystem")
                            ?? _fileWatcher?.State.CurrentSystem
                            ?? "";
                        string controlling = JsonElementExtensions.GetStr(data, "ControllingPower") ?? "";
                        string ppState = JsonElementExtensions.GetStr(data, "PowerplayState") ?? "";
                        double? ctrlPct = NormalizeProgressPercent(JsonElementExtensions.GetDouble(data, "PowerplayStateControlProgress"));
                        int? reinf = JsonElementExtensions.GetInt(data, "PowerplayStateReinforcement");
                        int? under = JsonElementExtensions.GetInt(data, "PowerplayStateUndermining");
                        string economy = JsonElementExtensions.GetStr(data, "SystemEconomy_Localised")
                            ?? JsonElementExtensions.GetStr(data, "SystemEconomy")
                            ?? "";
                        _currentEconomy = economy;

                        string conflict = ParseConflictSummary(data);
                        string role = ClassifyTacticalRole(_pledgedPower, controlling, ppState);
                        _currentSystem = new PowerplaySystemStatus(
                            sysName,
                            controlling,
                            ppState,
                            ctrlPct,
                            reinf,
                            under,
                            role,
                            conflict);
                        changed = true;
                        break;
                    }
            }

            if (changed)
            {
                // Re-classify active system role whenever pledge changes.
                string updatedRole = ClassifyTacticalRole(
                    _pledgedPower,
                    _currentSystem.ControllingPower,
                    _currentSystem.PowerplayState);
                if (!string.Equals(updatedRole, _currentSystem.TacticalRole, StringComparison.Ordinal))
                    _currentSystem = _currentSystem with { TacticalRole = updatedRole };

                updated = BuildSnapshotLocked(evtUtc);
                Volatile.Write(ref _current, updated);
            }
        }

        if (updated is not null && Volatile.Read(ref _disposed) == 0)
            PublishSnapshot(updated);
    }

    private void PublishSnapshot(PowerplayTacticalSnapshot snapshot)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(SnapshotUpdated))
        {
            try { handler(snapshot); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("PowerplayTactical", $"Snapshot subscriber failed: {ex.Message}"); }
        }
    }

    private void EnsureActiveCycleLocked(DateTimeOffset evtUtc)
    {
        if (evtUtc >= _activeCycleEndUtc)
        {
            (_activeCycleStartUtc, _activeCycleEndUtc) = GetWeeklyCycleBoundsUtc(evtUtc);
            _weeklyCycleMerits = 0;
        }
    }

    private PowerplayTacticalSnapshot BuildSnapshotLocked(DateTimeOffset referenceUtc)
    {
        var (effRank, nextMerits, toNext, pct) = ComputeRankProgression(_rank, _totalMerits);
        double meritsPerHour = 0;
        if (_sessionMerits > 0 && _sessionStartedUtc.HasValue)
        {
            double elapsedHours = Math.Max((referenceUtc - _sessionStartedUtc.Value).TotalHours, 1.0 / 60.0);
            meritsPerHour = Math.Round(_sessionMerits / elapsedHours, 1);
        }

        var suggestions = BuildActivitySuggestions(_currentSystem, _pledgedPower, _currentEconomy, GetLanguage());
        return new PowerplayTacticalSnapshot(
            _pledgedPower,
            effRank,
            _totalMerits,
            nextMerits,
            toNext,
            pct,
            _sessionMerits,
            meritsPerHour,
            _weeklyCycleMerits,
            _activeCycleEndUtc,
            _timePledgedSeconds,
            _currentSystem,
            suggestions,
            referenceUtc);
    }

    private static double? NormalizeProgressPercent(double? raw)
    {
        if (!raw.HasValue || !double.IsFinite(raw.Value))
            return null;
        double val = raw.Value <= 1.5 ? raw.Value * 100.0 : raw.Value;
        return Math.Round(Math.Clamp(val, 0.0, 200.0), 1);
    }

    private static string ParseConflictSummary(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object ||
            !data.TryGetProperty("PowerplayConflictProgress", out var arr) ||
            arr.ValueKind != JsonValueKind.Array)
        {
            return "";
        }

        var parts = new List<string>();
        foreach (var item in arr.EnumerateArray())
        {
            string? p = JsonElementExtensions.GetStr(item, "Power");
            double? pct = NormalizeProgressPercent(JsonElementExtensions.GetDouble(item, "ConflictProgress"));
            if (!string.IsNullOrWhiteSpace(p) && pct.HasValue)
                parts.Add($"{p} {pct.Value.ToString("0.#", CultureInfo.InvariantCulture)}%");
        }
        return string.Join(" vs ", parts.Take(3));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
    }
}
