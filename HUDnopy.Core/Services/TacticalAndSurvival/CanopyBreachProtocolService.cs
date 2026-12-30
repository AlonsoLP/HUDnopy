// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/TacticalAndSurvival/CanopyBreachProtocolService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Canopy breach countdown tracker calibrated by Life Support grade,
//              Iron/Nickel O2 synthesis charge counter, and opt-in nearest Repair
//              station finder within single-jump range.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Manages emergency Life Support countdowns, synthesis stock checks (2 Iron + 1 Nickel),
/// and opt-in nearest repair station lookup when a ship canopy breaches.
/// </summary>
public sealed class CanopyBreachProtocolService : IDisposable
{
    private static readonly TimeSpan StatusDeactivationGrace = TimeSpan.FromSeconds(5);

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly SpanshSystemDataService _spansh;
    private readonly ShipAutonomyService _autonomy;
    private readonly Lock _sync = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly SemaphoreSlim _activeSignal = new(0, 1);
    private readonly Task _tickTask;

    private CanopyBreachSnapshot _current = CanopyBreachSnapshot.Empty;
    private volatile bool _active;
    private bool _statusConfirmedBreached;
    private DateTimeOffset _breachStartedUtc;
    private DateTimeOffset _breachActivatedWallUtc;
    private string _nearestRepairSystem = "";
    private string _nearestRepairStation = "";
    private double? _nearestRepairDistLy;
    private bool _repairSearchAttempted;
    private long _generation;
    private int _disposed;

    public CanopyBreachSnapshot Current => Volatile.Read(ref _current);

    private string OpsLoc(string key)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return OperationsTranslations.ForLanguage(lang)[key];
    }

    private string OpsLocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, OpsLoc(key), args);

    public CanopyBreachSnapshot GetSnapshot(bool hideLocation)
    {
        var snap = Volatile.Read(ref _current);
        if (!hideLocation ||
            (!snap.Active &&
             string.IsNullOrWhiteSpace(snap.NearestRepairSystem) &&
             string.IsNullOrWhiteSpace(snap.NearestRepairStation)))
            return snap;
        string sys = !string.IsNullOrWhiteSpace(snap.NearestRepairSystem) ? StreamerPrivacyService.RedactedTag : snap.NearestRepairSystem;
        string st = !string.IsNullOrWhiteSpace(snap.NearestRepairStation) ? StreamerPrivacyService.RedactedTag : snap.NearestRepairStation;
        string guidance = snap.Active
            ? OpsLocFmt("canopyActiveGuidanceFmt", snap.RemainingDisplay, snap.LifeSupportGrade, snap.SynthesisChargesAvailable, snap.IronCount, snap.NickelCount, StreamerPrivacyService.RedactedTag)
            : snap.GuidanceText;
        return snap with
        {
            NearestRepairSystem = sys,
            NearestRepairStation = st,
            GuidanceText = guidance
        };
    }

    public event Action<CanopyBreachSnapshot>? SnapshotUpdated;
    public event Action<CanopyBreachSnapshot>? BreachActivated;

    public CanopyBreachProtocolService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents,
        SpanshSystemDataService spansh,
        ShipAutonomyService autonomy)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _spansh = spansh ?? throw new ArgumentNullException(nameof(spansh));
        _autonomy = autonomy ?? throw new ArgumentNullException(nameof(autonomy));

        _gameEvents.JournalEventReceived += OnJournalEventReceived;
        _fileWatcher.StateUpdated += OnShipStateUpdated;
        _tickTask = Task.Run(RunCountdownLoopAsync);
        EvaluateNow(DateTimeOffset.UtcNow);
    }

    public static (string Grade, int MaxSeconds) ResolveLifeSupportSpec(ShipState state)
    {
        var mod = state.ShipModules.FirstOrDefault(static m =>
            m is not null &&
            ((m.Slot ?? "").Equals("LifeSupport", StringComparison.OrdinalIgnoreCase) ||
             (m.Item ?? "").Contains("lifesupport", StringComparison.OrdinalIgnoreCase)));

        string item = mod?.Item ?? "";
        if (item.Contains("_class5", StringComparison.OrdinalIgnoreCase)) return ("A", 1500);
        if (item.Contains("_class4", StringComparison.OrdinalIgnoreCase)) return ("B", 900);
        if (item.Contains("_class3", StringComparison.OrdinalIgnoreCase)) return ("C", 600);
        if (item.Contains("_class2", StringComparison.OrdinalIgnoreCase)) return ("D", 450);
        if (item.Contains("_class1", StringComparison.OrdinalIgnoreCase)) return ("E", 300);
        return ("D", 450);
    }

    public static (int Charges, int Iron, int Nickel) CountOxygenSynthesisCharges(ShipState state)
    {
        int iron = 0;
        int nickel = 0;
        foreach (var mat in state.MaterialsInventory)
        {
            if (mat is null)
                continue;
            string name = mat.Name ?? "";
            string disp = mat.DisplayName ?? "";
            if (name.Equals("iron", StringComparison.OrdinalIgnoreCase) ||
                disp.Equals("Iron", StringComparison.OrdinalIgnoreCase))
                iron += Math.Max(0, mat.Count);
            else if (name.Equals("nickel", StringComparison.OrdinalIgnoreCase) ||
                     disp.Equals("Nickel", StringComparison.OrdinalIgnoreCase))
                nickel += Math.Max(0, mat.Count);
        }

        return (Math.Min(iron / 2, nickel), iron, nickel);
    }

    /// <summary>
    /// Resets active breach state and cached repair station when switching commander profile.
    /// </summary>
    public void ResetForCommanderSwitch()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_sync)
        {
            _generation++;
            _active = false;
            _statusConfirmedBreached = false;
            _repairSearchAttempted = false;
            _nearestRepairSystem = "";
            _nearestRepairStation = "";
            _nearestRepairDistLy = null;
        }
        BuildAndPublishSnapshot(DateTimeOffset.UtcNow);
    }

    public static string FormatMmSs(int totalSeconds)
    {
        int clamped = Math.Max(0, totalSeconds);
        return string.Create(CultureInfo.InvariantCulture, $"{clamped / 60:00}:{clamped % 60:00}");
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsHistorical || ev.IsReplay || _fileWatcher.IsReplayMode)
            return;

        if (string.Equals(ev.EventType, "CockpitBreached", StringComparison.OrdinalIgnoreCase))
        {
            DateTimeOffset evUtc = ev.Timestamp == default ? DateTimeOffset.UtcNow : ev.Timestamp.ToUniversalTime();
            lock (_sync)
            {
                _active = true;
                _statusConfirmedBreached = _fileWatcher.State.CockpitBreached;
                _breachStartedUtc = evUtc;
                _breachActivatedWallUtc = DateTimeOffset.UtcNow;
                _repairSearchAttempted = false;
                _nearestRepairSystem = "";
                _nearestRepairStation = "";
                _nearestRepairDistLy = null;
            }
            SignalCountdownLoop();

            var snap = BuildAndPublishSnapshot(DateTimeOffset.UtcNow);
            PublishBreachActivated(ShouldRedactAlertLocation() ? GetSnapshot(hideLocation: true) : snap);

            bool spanshEnabled;
            lock (ConfigService.StateSyncRoot)
                spanshEnabled = _configService.Current.EnableSpanshSystemData;

            if (spanshEnabled && !CommunitySyncHelpers.CaptureGlobalPrivacyFlags(_configService).HideLocation)
            {
                try { _ = RefreshNearestRepairStationAsync(_lifetimeCts.Token); }
                catch (ObjectDisposedException) { }
            }
        }
        else if (string.Equals(ev.EventType, "Synthesis", StringComparison.OrdinalIgnoreCase))
        {
            DateTimeOffset evUtc = ev.Timestamp == default ? DateTimeOffset.UtcNow : ev.Timestamp.ToUniversalTime();
            string synthName = JsonElementExtensions.GetStr(ev.Data, "Name") ?? "";
            if (synthName.Contains("Life Support", StringComparison.OrdinalIgnoreCase) ||
                synthName.Contains("LifeSupport", StringComparison.OrdinalIgnoreCase))
            {
                bool wasActive;
                lock (_sync)
                {
                    wasActive = _active;
                    if (_active)
                    {
                        _breachStartedUtc = evUtc;
                        _breachActivatedWallUtc = DateTimeOffset.UtcNow;
                    }
                }
                if (wasActive)
                    BuildAndPublishSnapshot(DateTimeOffset.UtcNow);
            }
        }
        else if (string.Equals(ev.EventType, "Docked", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(ev.EventType, "Repair", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(ev.EventType, "RepairAll", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(ev.EventType, "Died", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(ev.EventType, "Resurrect", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(ev.EventType, "LoadGame", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(ev.EventType, "SelfDestruct", StringComparison.OrdinalIgnoreCase))
        {
            bool deactivated = false;
            lock (_sync)
            {
                if (_active)
                {
                    _active = false;
                    _statusConfirmedBreached = false;
                    deactivated = true;
                }
            }
            if (deactivated)
                BuildAndPublishSnapshot(DateTimeOffset.UtcNow);
        }
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is null || _fileWatcher.IsReplayMode)
            return;

        if (!_active && !(state.HasStatusTelemetry && state.CockpitBreached))
            return;

        bool changed = false;
        bool activateFromStatus = false;
        DateTimeOffset now = DateTimeOffset.UtcNow;
        lock (_sync)
        {
            if (state.HasStatusTelemetry && state.CockpitBreached)
            {
                _statusConfirmedBreached = true;
                if (!_active)
                {
                    _active = true;
                    _breachStartedUtc = now;
                    _breachActivatedWallUtc = now;
                    _repairSearchAttempted = false;
                    changed = true;
                    activateFromStatus = true;
                }
            }
            else if (_active && !state.CockpitBreached)
            {
                // Avoid clearing a fresh Journal CockpitBreached due to a stale Status.json frame before the flag flips.
                if (_statusConfirmedBreached || (now - _breachActivatedWallUtc) >= StatusDeactivationGrace)
                {
                    _active = false;
                    _statusConfirmedBreached = false;
                    changed = true;
                }
            }
        }

        if (activateFromStatus)
        {
            SignalCountdownLoop();
            var snap = BuildAndPublishSnapshot(now);
            PublishBreachActivated(ShouldRedactAlertLocation() ? GetSnapshot(hideLocation: true) : snap);

            bool spanshEnabled;
            lock (ConfigService.StateSyncRoot)
                spanshEnabled = _configService.Current.EnableSpanshSystemData;

            if (spanshEnabled && !CommunitySyncHelpers.CaptureGlobalPrivacyFlags(_configService).HideLocation)
            {
                try { _ = RefreshNearestRepairStationAsync(_lifetimeCts.Token); }
                catch (ObjectDisposedException) { }
            }
        }
        else if (changed)
        {
            BuildAndPublishSnapshot(now);
        }
    }

    private void SignalCountdownLoop()
    {
        try
        {
            if (_activeSignal.CurrentCount == 0)
                _activeSignal.Release();
        }
        catch (SemaphoreFullException) { }
        catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// Opt-in lookup of the nearest station offering Repair services (pad-filtered via Spansh when enabled).
    /// Performs zero network requests when Spansh integration is disabled.
    /// </summary>
    public async Task RefreshNearestRepairStationAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        CancellationTokenSource? linked = null;
        try
        {
            linked = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return;
        }

        using (linked)
        {
            long gen;
            lock (_sync)
                gen = _generation;

            CancellationToken effectiveCt = linked.Token;
            bool spanshEnabled;
            bool hideGlobalLocation;
            lock (ConfigService.StateSyncRoot)
            {
                spanshEnabled = _configService.Current.EnableSpanshSystemData;
                var p = StreamerPrivacyService.CaptureSettings(_configService.Current);
                hideGlobalLocation = p.Enabled && !string.Equals(p.Scope, "obs-only", StringComparison.OrdinalIgnoreCase) && p.HideLocation;
            }

            var state = _fileWatcher.State;
            if (!spanshEnabled || hideGlobalLocation || string.IsNullOrWhiteSpace(state.CurrentSystem) || state.CurrentSystem == "---")
            {
                var spanshSnap = _spansh.State.Snapshot;
                bool sameSys = spanshSnap is not null &&
                               !string.IsNullOrWhiteSpace(state.CurrentSystem) &&
                               state.CurrentSystem != "---" &&
                               string.Equals(spanshSnap.Name?.Trim(), state.CurrentSystem.Trim(), StringComparison.OrdinalIgnoreCase);
                bool largePad = EngineeringShoppingPlannerService.IsLargeShip(state.ShipType) ||
                                EngineeringShoppingPlannerService.IsLargeShip(state.ShipTypeInternal);
                var localStation = sameSys
                    ? spanshSnap!.Stations
                        .Where(s => s is not null &&
                                    !string.IsNullOrWhiteSpace(s.Name) &&
                                    !(s.Type ?? "").Contains("Carrier", StringComparison.OrdinalIgnoreCase) &&
                                    (!largePad || ShipPadSizeCatalog.IsCompatible("L", ShipPadSizeCatalog.InferStationMaxPadSize(s.Type))))
                        .OrderBy(static s => s.DistanceToArrival ?? double.MaxValue)
                        .FirstOrDefault()
                    : null;
                lock (_sync)
                {
                    if (gen != _generation || Volatile.Read(ref _disposed) != 0)
                        return;
                    _repairSearchAttempted = true;
                    if (localStation is not null)
                    {
                        _nearestRepairSystem = state.CurrentSystem;
                        _nearestRepairStation = localStation.Name;
                        _nearestRepairDistLy = 0.0;
                    }
                }
                BuildAndPublishSnapshot(DateTimeOffset.UtcNow);
                return;
            }

            try
            {
                bool largePad = EngineeringShoppingPlannerService.IsLargeShip(state.ShipType) ||
                                EngineeringShoppingPlannerService.IsLargeShip(state.ShipTypeInternal);
                var (ok, results, _) = await _spansh.SearchNearestServicesAsync(
                    "repair",
                    state.CurrentSystem,
                    state.StarPos,
                    effectiveCt,
                    forceRefresh: false,
                    requireLargePad: largePad).ConfigureAwait(false);

                lock (_sync)
                {
                    if (gen != _generation || Volatile.Read(ref _disposed) != 0)
                        return;
                    _repairSearchAttempted = true;
                    if (ok && results.Count > 0)
                    {
                        var top = results[0];
                        _nearestRepairSystem = top.SystemName;
                        _nearestRepairStation = top.StationName;
                        _nearestRepairDistLy = TryParseDistanceLy(top.DistanceDisplay);
                    }
                }

                BuildAndPublishSnapshot(DateTimeOffset.UtcNow);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                // Ignore shutdown cancellation
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("CanopyProtocol", $"Nearest repair lookup failed: {ex.Message}");
            }
        }
    }

    public void EvaluateNow(DateTimeOffset? utcNow = null) =>
        BuildAndPublishSnapshot(utcNow ?? DateTimeOffset.UtcNow);

    public void RefreshForLanguage()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        BuildAndPublishSnapshot(DateTimeOffset.UtcNow);
    }

    private CanopyBreachSnapshot BuildAndPublishSnapshot(DateTimeOffset utcNow)
    {
        var state = _fileWatcher.State;
        var (grade, maxSec) = ResolveLifeSupportSpec(state);
        var (charges, iron, nickel) = CountOxygenSynthesisCharges(state);
        double jumpRange = _autonomy.Current.CurrentJumpRangeLy;
        bool spanshEnabled;
        lock (ConfigService.StateSyncRoot)
            spanshEnabled = _configService.Current.EnableSpanshSystemData;

        CanopyBreachSnapshot next;
        lock (_sync)
        {
            double rawRemaining = maxSec - (utcNow - _breachStartedUtc).TotalSeconds;
            int remainingSec = _active
                ? (double.IsFinite(rawRemaining) ? (int)Math.Clamp(Math.Ceiling(rawRemaining), 0.0, maxSec) : maxSec)
                : maxSec;
            string remainingDisplay = FormatMmSs(remainingSec);
            bool withinJump = _nearestRepairDistLy.HasValue && jumpRange > 0 && _nearestRepairDistLy.Value <= jumpRange;

            string stationLabel = !string.IsNullOrWhiteSpace(_nearestRepairStation)
                ? (_nearestRepairDistLy.HasValue
                    ? string.Create(CultureInfo.InvariantCulture, $"{_nearestRepairSystem} · {_nearestRepairStation} ({_nearestRepairDistLy.Value:0.0} Ly)")
                    : $"{_nearestRepairSystem} · {_nearestRepairStation}")
                : (spanshEnabled ? OpsLoc("canopySearchingRepair") : OpsLoc("canopyEnableSpansh"));

            string guidance = _active
                ? OpsLocFmt("canopyActiveGuidanceFmt", remainingDisplay, grade, charges, iron, nickel, stationLabel)
                : OpsLocFmt("canopyStandbyGuidanceFmt", grade, remainingDisplay, charges, iron, nickel);

            next = new CanopyBreachSnapshot(
                Active: _active,
                LifeSupportGrade: grade,
                MaxOxygenSeconds: maxSec,
                RemainingSeconds: remainingSec,
                RemainingDisplay: remainingDisplay,
                SynthesisChargesAvailable: charges,
                IronCount: iron,
                NickelCount: nickel,
                RepairSearchAttempted: _repairSearchAttempted,
                NearestRepairSystem: _nearestRepairSystem,
                NearestRepairStation: _nearestRepairStation,
                NearestRepairDistanceLy: _nearestRepairDistLy,
                WithinSingleJump: withinJump,
                GuidanceText: guidance);

            Volatile.Write(ref _current, next);
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            foreach (var handler in Delegate.EnumerateInvocationList(SnapshotUpdated))
            {
                try { handler(next); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("CanopyProtocol", $"Snapshot subscriber failed: {ex.Message}"); }
            }
        }
        return next;
    }

    private bool ShouldRedactAlertLocation()
    {
        lock (ConfigService.StateSyncRoot)
        {
            var p = StreamerPrivacyService.CaptureSettings(_configService.Current);
            return p.HideLocation &&
                   (StreamerPrivacyService.ShouldRedact(p, "alert") ||
                    StreamerPrivacyService.ShouldRedact(p, "desktop"));
        }
    }

    private void PublishBreachActivated(CanopyBreachSnapshot snap)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(BreachActivated))
        {
            try { handler(snap); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("CanopyProtocol", $"BreachActivated subscriber failed: {ex.Message}"); }
        }
    }

    private async Task RunCountdownLoopAsync()
    {
        var token = _lifetimeCts.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                bool active;
                lock (_sync)
                    active = _active;

                if (!active)
                {
                    await _activeSignal.WaitAsync(token).ConfigureAwait(false);
                    continue;
                }

                await Task.Delay(1000, token).ConfigureAwait(false);
                lock (_sync)
                    active = _active;
                if (active && Volatile.Read(ref _disposed) == 0)
                    BuildAndPublishSnapshot(DateTimeOffset.UtcNow);
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown
        }
        catch (ObjectDisposedException)
        {
            // Clean shutdown
        }
    }

    private static double? TryParseDistanceLy(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        string token = raw.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];

        if (!token.Contains(','))
        {
            return double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double plain) &&
                   double.IsFinite(plain)
                ? plain
                : null;
        }

        if (token.Contains('.'))
        {
            return double.TryParse(token, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double grouped) &&
                   double.IsFinite(grouped)
                ? grouped
                : null;
        }

        int firstComma = token.IndexOf(',');
        int lastComma = token.LastIndexOf(',');
        int decimals = token.Length - firstComma - 1;
        if (firstComma == lastComma && decimals > 0 && decimals != 3)
        {
            string normalized = token.Replace(',', '.');
            return double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out double commaDecimal) &&
                   double.IsFinite(commaDecimal)
                ? commaDecimal
                : null;
        }

        return double.TryParse(token, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out double thousands) &&
               double.IsFinite(thousands)
            ? thousands
            : null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        try { _lifetimeCts.Cancel(); } catch { }
        try { Task.WhenAny(_tickTask, Task.Delay(300)).GetAwaiter().GetResult(); } catch { }
        if (_tickTask.IsCompleted)
        {
            try { _lifetimeCts.Dispose(); } catch { }
            try { _activeSignal.Dispose(); } catch { }
        }
    }
}
