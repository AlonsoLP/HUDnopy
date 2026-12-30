// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/TacticalAndSurvival/AntiXenoTacticalService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Headless Anti-Xeno (AX) tactical assistant tracking caustic damage,
//              Thargoid Shutdown Field / EMP cues, and variant-level kill bonds.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Tracks Anti-Xeno combat events: caustic damage warnings, Thargoid Shutdown Field / EMP alerts,
/// and per-variant Thargoid kill bond breakdowns without blocking or holding locks during callbacks.
/// </summary>
public sealed class AntiXenoTacticalService : IDisposable
{
    private const double CausticAlertCooldownSeconds = 12.0;
    private const double ShutdownAlertCooldownSeconds = 8.0;
    private const double ShutdownBannerExpirySeconds = 12.0;

    private static readonly FrozenSet<string> LiveHandledEvents = new[]
    {
        "ReceiveText", "Music", "FactionKillBond", "FSDJump", "SupercruiseEntry",
        "Docked", "RepairAll", "Resurrect", "Died"
    }.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> HistoricalHandledEvents = new[]
    {
        "FactionKillBond", "FSDJump", "SupercruiseEntry",
        "Docked", "RepairAll", "Resurrect", "Died"
    }.ToFrozenSet(StringComparer.Ordinal);

    private readonly EliteFileWatcherService _watcher;
    private readonly IGameEventSource _eventHub;
    private readonly ConfigService _configService;
    private readonly Lock _sync = new();

    private AntiXenoTacticalSnapshot _currentSnapshot = AntiXenoTacticalSnapshot.Empty;
    private bool _inThargoidEncounter;
    private volatile bool _causticActive;
    private volatile bool _shutdownFieldWarning;
    private string _activeAlertCue = "";
    private DateTimeOffset _lastCausticAlertUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastShutdownAlertUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _shutdownWarningUtc = DateTimeOffset.MinValue;
    private DateTimeOffset? _sessionStartUtc;

    private int _scouts;
    private int _hunters;
    private int _cyclops;
    private int _basilisk;
    private int _medusa;
    private int _hydra;
    private int _orthrus;

    private long _scoutCredits;
    private long _hunterCredits;
    private long _cyclopsCredits;
    private long _basiliskCredits;
    private long _medusaCredits;
    private long _hydraCredits;
    private long _orthrusCredits;

    private int _disposed;

    /// <summary>Raised outside internal locks whenever the AX tactical snapshot changes.</summary>
    public event Action<AntiXenoTacticalSnapshot>? SnapshotUpdated;

    /// <summary>Raised outside internal locks for live AX voice/alert cues: (title, message, isCritical).</summary>
    public event Action<string, string, bool>? PriorityVoiceAlertRequested;

    /// <summary>Latest immutable Anti-Xeno tactical snapshot.</summary>
    public AntiXenoTacticalSnapshot CurrentSnapshot => Volatile.Read(ref _currentSnapshot);

    /// <summary>
    /// Initializes the headless Anti-Xeno tactical service and subscribes to telemetry feeds.
    /// </summary>
    public AntiXenoTacticalService(
        EliteFileWatcherService watcher,
        IGameEventSource eventHub,
        ConfigService configService)
    {
        _watcher = watcher ?? throw new ArgumentNullException(nameof(watcher));
        _eventHub = eventHub ?? throw new ArgumentNullException(nameof(eventHub));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));

        _watcher.StateUpdated += OnStateUpdated;
        _eventHub.JournalEventReceived += OnJournalEventReceived;
    }

    /// <summary>
    /// Clears active caustic and shutdown warning banners and republishes the snapshot.
    /// </summary>
    public void ClearCaustic()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        AntiXenoTacticalSnapshot snap;
        lock (_sync)
        {
            _causticActive = false;
            _overheatStartUtc = null;
            _shutdownFieldWarning = false;
            _activeAlertCue = "";
            snap = BuildSnapshotLocked();
            Volatile.Write(ref _currentSnapshot, snap);
        }

        PublishSnapshot(snap);
    }

    /// <summary>
    /// Resets session AX kill counts, credits, and active warnings.
    /// </summary>
    public void ResetSession()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        AntiXenoTacticalSnapshot snap;
        lock (_sync)
        {
            _inThargoidEncounter = false;
            _causticActive = false;
            _overheatStartUtc = null;
            _shutdownFieldWarning = false;
            _activeAlertCue = "";
            _sessionStartUtc = null;
            _lastCausticAlertUtc = DateTimeOffset.MinValue;
            _lastShutdownAlertUtc = DateTimeOffset.MinValue;
            _shutdownWarningUtc = DateTimeOffset.MinValue;

            _scouts = _hunters = _cyclops = _basilisk = _medusa = _hydra = _orthrus = 0;
            _scoutCredits = _hunterCredits = _cyclopsCredits = _basiliskCredits = _medusaCredits = _hydraCredits = _orthrusCredits = 0;

            snap = BuildSnapshotLocked();
            Volatile.Write(ref _currentSnapshot, snap);
        }

        PublishSnapshot(snap);
    }

    private IReadOnlyDictionary<string, string> Ops() =>
        OperationsTranslations.ForLanguage(_configService.Current.InterfaceLanguage);

    /// <summary>Rebuilds the AX tactical snapshot with updated localization strings after a language change.</summary>
    public void RefreshForLanguage()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        AntiXenoTacticalSnapshot snap;
        lock (_sync)
        {
            RefreshAlertCueLocked();
            snap = BuildSnapshotLocked();
            Volatile.Write(ref _currentSnapshot, snap);
        }

        PublishSnapshot(snap);
    }

    /// <summary>
    /// Builds a concise tactical status report suitable for COVAS voice readback without LLM inference.
    /// </summary>
    public string BuildVoiceSummary(bool forceHideCredits = false)
    {
        var ops = Ops();
        var snap = CurrentSnapshot;
        var alerts = new List<string>();
        if (snap.CausticActive)
            alerts.Add(ops["axCausticAlertMsg"]);
        if (snap.ShutdownFieldWarning)
            alerts.Add(ops["axSurgeAlertMsg"]);

        string threat = alerts.Count > 0 ? string.Join(" ", alerts) : ops["axVoiceNoThreat"];
        if (snap.TotalKills == 0)
            return string.Format(CultureInfo.InvariantCulture, ops["axVoiceStatusZeroFmt"], threat);

        var parts = new List<string>();
        if (snap.Hydra > 0) parts.Add($"{snap.Hydra} Hydra");
        if (snap.Medusa > 0) parts.Add($"{snap.Medusa} Medusa");
        if (snap.Orthrus > 0) parts.Add($"{snap.Orthrus} Orthrus");
        if (snap.Basilisk > 0) parts.Add($"{snap.Basilisk} Basilisk");
        if (snap.Cyclops > 0) parts.Add($"{snap.Cyclops} Cyclops");
        if (snap.Hunters > 0) parts.Add($"{snap.Hunters} Hunter");
        if (snap.Scouts > 0) parts.Add($"{snap.Scouts} Scout");

        StreamerPrivacySettings privacy;
        lock (ConfigService.StateSyncRoot)
            privacy = StreamerPrivacyService.CaptureSettings(_configService.Current);
        bool hideCredits = forceHideCredits || (StreamerPrivacyService.ShouldRedact(privacy, "tts") && privacy.HideCredits);

        string bondsPart = hideCredits
            ? ""
            : string.Format(CultureInfo.InvariantCulture, ops["axVoiceBondsSuffixFmt"], snap.TotalAxBonds.ToString("N0", CultureInfo.InvariantCulture));
        return string.Format(CultureInfo.InvariantCulture, ops["axVoiceStatusKillsFmt"], threat, snap.TotalKills, string.Join(", ", parts), bondsPart);
    }

    private void OnStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || _watcher.IsReplayMode || state is null)
            return;

        if (!_causticActive && !_shutdownFieldWarning)
            return;

        AntiXenoTacticalSnapshot? updated = null;
        var now = DateTimeOffset.UtcNow;

        lock (_sync)
        {
            bool changed = false;
            if (_causticActive)
            {
                if (state.Docked)
                {
                    _causticActive = false;
                    _overheatStartUtc = null;
                    changed = true;
                }
                else if (state.OverHeating)
                {
                    _overheatStartUtc ??= now;
                    // Status.json OverHeating triggers at 100%, while burning off caustic requires sustained >180% heat.
                    if ((now - _overheatStartUtc.Value).TotalSeconds >= 8.0)
                    {
                        _causticActive = false;
                        _overheatStartUtc = null;
                        changed = true;
                    }
                }
                else
                {
                    _overheatStartUtc = null;
                }
            }
            else
            {
                _overheatStartUtc = null;
            }

            if (_shutdownFieldWarning && (now - _shutdownWarningUtc).TotalSeconds >= ShutdownBannerExpirySeconds)
            {
                _shutdownFieldWarning = false;
                changed = true;
            }

            if (changed)
            {
                RefreshAlertCueLocked();
                updated = BuildSnapshotLocked();
                Volatile.Write(ref _currentSnapshot, updated);
            }
        }

        if (updated is not null)
            PublishSnapshot(updated);
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || gameEvent.IsReplay || _watcher.IsReplayMode)
            return;

        bool isLiveEvent = !gameEvent.IsHistorical;
        if (!(isLiveEvent ? LiveHandledEvents : HistoricalHandledEvents).Contains(gameEvent.EventType))
            return;

        if (gameEvent.EventType == "Music")
        {
            string track = JsonElementExtensions.GetStr(gameEvent.Data, "MusicTrack") ?? "";
            if (!track.Contains("Thargoid", StringComparison.OrdinalIgnoreCase))
                return;
        }

        bool alertsEnabled = false;
        if (isLiveEvent && gameEvent.EventType is "ReceiveText" or "Music")
        {
            lock (ConfigService.StateSyncRoot)
                alertsEnabled = _configService.Current.EnableAxTacticalAlerts;
        }

        AntiXenoTacticalSnapshot? updated = null;
        string? alertTitle = null;
        string? alertMessage = null;
        bool alertCritical = false;

        lock (_sync)
        {
            bool changed = false;
            var now = gameEvent.Timestamp == default ? DateTimeOffset.UtcNow : gameEvent.Timestamp;

            switch (gameEvent.EventType)
            {
                case "ReceiveText":
                {
                    if (!isLiveEvent)
                        break;

                    string channel = (JsonElementExtensions.GetStr(gameEvent.Data, "Channel") ?? "").Trim();
                    if (!string.IsNullOrEmpty(channel) &&
                        !string.Equals(channel, "npc", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(channel, "system", StringComparison.OrdinalIgnoreCase))
                    {
                        break;
                    }

                    string rawMsg = JsonElementExtensions.GetStr(gameEvent.Data, "Message") ?? "";
                    string locMsg = JsonElementExtensions.GetStr(gameEvent.Data, "Message_Localised") ?? "";
                    string combined = $"{rawMsg} {locMsg}".Trim();

                    if (IsCausticRemovedMessage(combined))
                    {
                        if (_causticActive)
                        {
                            _causticActive = false;
                            _overheatStartUtc = null;
                            RefreshAlertCueLocked();
                            changed = true;
                        }
                    }
                    else if (IsCausticMessage(combined))
                    {
                        _inThargoidEncounter = true;
                        _causticActive = true;
                        _overheatStartUtc = null;
                        RefreshAlertCueLocked();
                        changed = true;

                        if (alertsEnabled &&
                            (DateTimeOffset.UtcNow - _lastCausticAlertUtc).TotalSeconds >= CausticAlertCooldownSeconds)
                        {
                            var ops = Ops();
                            _lastCausticAlertUtc = DateTimeOffset.UtcNow;
                            alertTitle = ops["axCausticAlertTitle"];
                            alertMessage = ops["axCausticAlertMsg"];
                            alertCritical = true;
                        }
                    }
                    else if (IsShutdownSurgeMessage(combined))
                    {
                        _inThargoidEncounter = true;
                        _shutdownFieldWarning = true;
                        _shutdownWarningUtc = DateTimeOffset.UtcNow;
                        RefreshAlertCueLocked();
                        changed = true;

                        if (alertsEnabled &&
                            (DateTimeOffset.UtcNow - _lastShutdownAlertUtc).TotalSeconds >= ShutdownAlertCooldownSeconds)
                        {
                            var ops = Ops();
                            _lastShutdownAlertUtc = DateTimeOffset.UtcNow;
                            alertTitle = ops["axSurgeAlertTitle"];
                            alertMessage = ops["axSurgeAlertMsg"];
                            alertCritical = true;
                        }
                    }
                    break;
                }

                case "Music":
                {
                    if (!isLiveEvent)
                        break;

                    string track = JsonElementExtensions.GetStr(gameEvent.Data, "MusicTrack") ?? "";
                    if (track.Contains("Thargoid", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!_inThargoidEncounter)
                        {
                            _inThargoidEncounter = true;
                            changed = true;
                        }

                        if (track.Contains("EMP", StringComparison.OrdinalIgnoreCase) ||
                            track.Contains("Shutdown", StringComparison.OrdinalIgnoreCase))
                        {
                            _shutdownFieldWarning = true;
                            _shutdownWarningUtc = DateTimeOffset.UtcNow;
                            RefreshAlertCueLocked();
                            changed = true;

                            if (alertsEnabled &&
                                (DateTimeOffset.UtcNow - _lastShutdownAlertUtc).TotalSeconds >= ShutdownAlertCooldownSeconds)
                            {
                                var ops = Ops();
                                _lastShutdownAlertUtc = DateTimeOffset.UtcNow;
                                alertTitle = ops["axSurgeAlertTitle"];
                                alertMessage = ops["axSurgeAlertMsg"];
                                alertCritical = true;
                            }
                        }
                    }
                    break;
                }

                case "FactionKillBond":
                {
                    string victim = JsonElementExtensions.GetStr(gameEvent.Data, "VictimFaction") ?? "";
                    string awarding = JsonElementExtensions.GetStr(gameEvent.Data, "AwardingFaction") ?? "";
                    long reward = JsonElementExtensions.GetLong(gameEvent.Data, "Reward") ?? 0;

                    if (reward > 0 && IsAxFactionBond(victim, awarding))
                    {
                        if (isLiveEvent)
                            _inThargoidEncounter = true;
                        _sessionStartUtc ??= now;
                        ClassifyAndAddKillLocked(reward, victim);
                        changed = true;
                    }
                    break;
                }

                case "FSDJump":
                case "SupercruiseEntry":
                {
                    if (_inThargoidEncounter || _shutdownFieldWarning)
                    {
                        _inThargoidEncounter = false;
                        _shutdownFieldWarning = false;
                        RefreshAlertCueLocked();
                        changed = true;
                    }
                    break;
                }

                case "Docked":
                case "RepairAll":
                case "Resurrect":
                case "Died":
                {
                    if (_causticActive || _shutdownFieldWarning || _inThargoidEncounter)
                    {
                        _causticActive = false;
                        _overheatStartUtc = null;
                        _shutdownFieldWarning = false;
                        _inThargoidEncounter = false;
                        RefreshAlertCueLocked();
                        changed = true;
                    }
                    break;
                }
            }

            if (changed)
            {
                updated = BuildSnapshotLocked();
                Volatile.Write(ref _currentSnapshot, updated);
            }
        }

        if (updated is not null)
            PublishSnapshot(updated);

        if (alertTitle is not null && alertMessage is not null)
            PublishPriorityVoiceAlert(alertTitle, alertMessage, alertCritical);
    }

    private DateTimeOffset? _overheatStartUtc;

    private static bool IsCausticRemovedMessage(string combined) =>
        combined.Contains("CausticRemoved", StringComparison.OrdinalIgnoreCase) ||
        (combined.Contains("caustic", StringComparison.OrdinalIgnoreCase) &&
         (combined.Contains("removed", StringComparison.OrdinalIgnoreCase) ||
          combined.Contains("cleared", StringComparison.OrdinalIgnoreCase) ||
          combined.Contains("neutralised", StringComparison.OrdinalIgnoreCase) ||
          combined.Contains("neutralized", StringComparison.OrdinalIgnoreCase)));

    private static bool IsCausticMessage(string combined) =>
        combined.Contains("caustic", StringComparison.OrdinalIgnoreCase) ||
        combined.Contains("corrosive", StringComparison.OrdinalIgnoreCase) ||
        combined.Contains("AX_CausticDamage", StringComparison.OrdinalIgnoreCase);

    private static bool IsShutdownSurgeMessage(string combined) =>
        combined.Contains("energy surge", StringComparison.OrdinalIgnoreCase) ||
        combined.Contains("shutdown", StringComparison.OrdinalIgnoreCase) ||
        combined.Contains("Thargoid_EMP", StringComparison.OrdinalIgnoreCase);

    private static bool IsAxFactionBond(string victimFaction, string awardingFaction) =>
        victimFaction.Contains("Thargoid", StringComparison.OrdinalIgnoreCase) ||
        awardingFaction.Contains("PilotsFederation", StringComparison.OrdinalIgnoreCase) ||
        awardingFaction.Contains("AntiXeno", StringComparison.OrdinalIgnoreCase) ||
        awardingFaction.Contains("$Faction_AX", StringComparison.OrdinalIgnoreCase);

    private void ClassifyAndAddKillLocked(long reward, string victimFaction)
    {
        if (reward >= 55_000_000)
        {
            _hydra++;
            _hydraCredits = JournalEventHelpers.SaturatingAdd(_hydraCredits, reward, 0, 0);
        }
        else if (reward >= 38_000_000)
        {
            if (victimFaction.Contains("Orthrus", StringComparison.OrdinalIgnoreCase))
            {
                _orthrus++;
                _orthrusCredits = JournalEventHelpers.SaturatingAdd(_orthrusCredits, reward, 0, 0);
            }
            else
            {
                _medusa++;
                _medusaCredits = JournalEventHelpers.SaturatingAdd(_medusaCredits, reward, 0, 0);
            }
        }
        else if (reward >= 22_000_000)
        {
            _basilisk++;
            _basiliskCredits = JournalEventHelpers.SaturatingAdd(_basiliskCredits, reward, 0, 0);
        }
        else if (reward >= 7_500_000)
        {
            _cyclops++;
            _cyclopsCredits = JournalEventHelpers.SaturatingAdd(_cyclopsCredits, reward, 0, 0);
        }
        else if (reward >= 4_000_000)
        {
            _hunters++;
            _hunterCredits = JournalEventHelpers.SaturatingAdd(_hunterCredits, reward, 0, 0);
        }
        else
        {
            _scouts++;
            _scoutCredits = JournalEventHelpers.SaturatingAdd(_scoutCredits, reward, 0, 0);
        }
    }

    private void RefreshAlertCueLocked()
    {
        var ops = Ops();
        if (_shutdownFieldWarning && _causticActive)
            _activeAlertCue = ops["axCueBoth"];
        else if (_shutdownFieldWarning)
            _activeAlertCue = ops["axCueSurge"];
        else if (_causticActive)
            _activeAlertCue = ops["axCueCaustic"];
        else
            _activeAlertCue = "";
    }

    private AntiXenoTacticalSnapshot BuildSnapshotLocked()
    {
        int totalKills = _scouts + _hunters + _cyclops + _basilisk + _medusa + _hydra + _orthrus;
        long totalBonds = JournalEventHelpers.SaturatingAdd(
            JournalEventHelpers.SaturatingAdd(_scoutCredits, _hunterCredits, _cyclopsCredits, _basiliskCredits),
            _medusaCredits,
            _hydraCredits,
            _orthrusCredits);

        double killsPerHour = 0;
        if (totalKills > 0 && _sessionStartUtc is DateTimeOffset startUtc)
        {
            double elapsedHours = Math.Max((DateTimeOffset.UtcNow - startUtc).TotalHours, 1.0 / 60.0);
            killsPerHour = Math.Round(totalKills / elapsedHours, 1);
        }

        var breakdown = new List<AntiXenoKillSummary>(7);
        if (_hydra > 0) breakdown.Add(new AntiXenoKillSummary("Hydra", _hydra, _hydraCredits, RareGoodsCatalog.FormatCredits(_hydraCredits)));
        if (_medusa > 0) breakdown.Add(new AntiXenoKillSummary("Medusa", _medusa, _medusaCredits, RareGoodsCatalog.FormatCredits(_medusaCredits)));
        if (_orthrus > 0) breakdown.Add(new AntiXenoKillSummary("Orthrus", _orthrus, _orthrusCredits, RareGoodsCatalog.FormatCredits(_orthrusCredits)));
        if (_basilisk > 0) breakdown.Add(new AntiXenoKillSummary("Basilisk", _basilisk, _basiliskCredits, RareGoodsCatalog.FormatCredits(_basiliskCredits)));
        if (_cyclops > 0) breakdown.Add(new AntiXenoKillSummary("Cyclops", _cyclops, _cyclopsCredits, RareGoodsCatalog.FormatCredits(_cyclopsCredits)));
        if (_hunters > 0) breakdown.Add(new AntiXenoKillSummary("Hunter (Glaive/Scythe)", _hunters, _hunterCredits, RareGoodsCatalog.FormatCredits(_hunterCredits)));
        if (_scouts > 0) breakdown.Add(new AntiXenoKillSummary("Scout", _scouts, _scoutCredits, RareGoodsCatalog.FormatCredits(_scoutCredits)));

        var ops = Ops();
        string stateLabel = _shutdownFieldWarning ? ops["axStateSurge"]
            : _causticActive ? ops["axStateCaustic"]
            : _inThargoidEncounter ? ops["axStateEngagement"]
            : ops["axStateStandby"];

        string summary = totalKills > 0
            ? string.Format(
                CultureInfo.InvariantCulture,
                ops["axSummaryKillsFmt"],
                stateLabel, totalKills, killsPerHour.ToString("0.0", CultureInfo.InvariantCulture), totalBonds.ToString("N0", CultureInfo.InvariantCulture))
            : string.Format(CultureInfo.InvariantCulture, ops["axSummaryZeroFmt"], stateLabel);

        return new AntiXenoTacticalSnapshot(
            InThargoidEncounter: _inThargoidEncounter,
            CausticActive: _causticActive,
            ShutdownFieldWarning: _shutdownFieldWarning,
            ActiveAlertCue: _activeAlertCue,
            TotalKills: totalKills,
            TotalAxBonds: totalBonds,
            KillsPerHour: killsPerHour,
            Scouts: _scouts,
            Hunters: _hunters,
            Cyclops: _cyclops,
            Basilisk: _basilisk,
            Medusa: _medusa,
            Hydra: _hydra,
            Orthrus: _orthrus,
            SummaryText: summary,
            Breakdown: breakdown);
    }

    private void PublishSnapshot(AntiXenoTacticalSnapshot snapshot)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(SnapshotUpdated))
        {
            try { handler(snapshot); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("AntiXenoTactical", "Snapshot subscriber failed.", ex); }
        }
    }

    private void PublishPriorityVoiceAlert(string title, string message, bool isCritical)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(PriorityVoiceAlertRequested))
        {
            try { handler(title, message, isCritical); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("AntiXenoTactical", "Voice alert subscriber failed.", ex); }
        }
    }

    /// <summary>Unsubscribes cleanly from telemetry feeds; safe against double-dispose.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _watcher.StateUpdated -= OnStateUpdated;
        _eventHub.JournalEventReceived -= OnJournalEventReceived;
    }
}
