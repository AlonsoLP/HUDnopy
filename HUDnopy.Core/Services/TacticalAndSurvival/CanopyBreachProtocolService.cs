// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/CanopyBreachProtocolService.cs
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
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Manages emergency Life Support countdowns, synthesis stock checks (2 Iron + 1 Nickel),
/// and opt-in nearest repair station lookup when a ship canopy breaches.
/// </summary>
public sealed class CanopyBreachProtocolService : IDisposable
{
    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly SpanshSystemDataService _spansh;
    private readonly ShipAutonomyService _autonomy;
    private readonly Lock _sync = new();
    private readonly CancellationTokenSource _lifetimeCts = new();
    private readonly Task _tickTask;

    private CanopyBreachSnapshot _current = CanopyBreachSnapshot.Empty;
    private bool _active;
    private DateTimeOffset _breachStartedUtc;
    private string _nearestRepairSystem = "";
    private string _nearestRepairStation = "";
    private double? _nearestRepairDistLy;
    private bool _repairSearchAttempted;
    private int _disposed;

    public CanopyBreachSnapshot Current => Volatile.Read(ref _current);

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
            m.Slot.Equals("LifeSupport", StringComparison.OrdinalIgnoreCase) ||
            m.Item.Contains("lifesupport", StringComparison.OrdinalIgnoreCase));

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
            if (mat.Name.Equals("iron", StringComparison.OrdinalIgnoreCase) ||
                mat.DisplayName.Equals("Iron", StringComparison.OrdinalIgnoreCase))
                iron += Math.Max(0, mat.Count);
            else if (mat.Name.Equals("nickel", StringComparison.OrdinalIgnoreCase) ||
                     mat.DisplayName.Equals("Nickel", StringComparison.OrdinalIgnoreCase))
                nickel += Math.Max(0, mat.Count);
        }

        return (Math.Min(iron / 2, nickel), iron, nickel);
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
            lock (_sync)
            {
                _active = true;
                _breachStartedUtc = ev.Timestamp;
                _repairSearchAttempted = false;
                _nearestRepairSystem = "";
                _nearestRepairStation = "";
                _nearestRepairDistLy = null;
            }

            var snap = BuildAndPublishSnapshot(DateTimeOffset.UtcNow);
            if (Volatile.Read(ref _disposed) == 0)
                BreachActivated?.Invoke(snap);

            bool spanshEnabled;
            lock (ConfigService.StateSyncRoot)
                spanshEnabled = _configService.Current.EnableSpanshSystemData;

            if (spanshEnabled)
            {
                try { _ = RefreshNearestRepairStationAsync(_lifetimeCts.Token); }
                catch (ObjectDisposedException) { }
            }
        }
        else if (string.Equals(ev.EventType, "Synthesis", StringComparison.OrdinalIgnoreCase))
        {
            string synthName = ev.Data.TryGetProperty("Name", out var np) && np.ValueKind == JsonValueKind.String
                ? (np.GetString() ?? "")
                : "";
            if (synthName.Contains("Life Support", StringComparison.OrdinalIgnoreCase) ||
                synthName.Contains("LifeSupport", StringComparison.OrdinalIgnoreCase))
            {
                bool wasActive;
                lock (_sync)
                {
                    wasActive = _active;
                    if (_active)
                        _breachStartedUtc = ev.Timestamp;
                }
                if (wasActive)
                    BuildAndPublishSnapshot(DateTimeOffset.UtcNow);
            }
        }
        else if (ev.EventType is "Docked" or "Repair" or "RepairAll" or "Died" or "Resurrect" or "LoadGame" or "SelfDestruct")
        {
            bool deactivated = false;
            lock (_sync)
            {
                if (_active)
                {
                    _active = false;
                    deactivated = true;
                }
            }
            if (deactivated)
                BuildAndPublishSnapshot(DateTimeOffset.UtcNow);
        }
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || _fileWatcher.IsReplayMode)
            return;

        bool changed = false;
        lock (_sync)
        {
            if (_active && !state.CockpitBreached)
            {
                _active = false;
                changed = true;
            }
        }

        if (changed)
            BuildAndPublishSnapshot(DateTimeOffset.UtcNow);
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
            CancellationToken effectiveCt = linked.Token;
            bool spanshEnabled;
            lock (ConfigService.StateSyncRoot)
                spanshEnabled = _configService.Current.EnableSpanshSystemData;

            var state = _fileWatcher.State;
            if (!spanshEnabled || string.IsNullOrWhiteSpace(state.CurrentSystem) || state.CurrentSystem == "---")
            {
                var localStation = _spansh.State.Snapshot?.Stations
                    .Where(static s => !string.IsNullOrWhiteSpace(s.Name) &&
                                       !s.Type.Contains("Carrier", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(static s => s.DistanceToArrival ?? double.MaxValue)
                    .FirstOrDefault();
                lock (_sync)
                {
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
            int remainingSec = _active
                ? Math.Clamp((int)Math.Ceiling(maxSec - (utcNow - _breachStartedUtc).TotalSeconds), 0, maxSec)
                : maxSec;
            string remainingDisplay = FormatMmSs(remainingSec);
            bool withinJump = _nearestRepairDistLy.HasValue && jumpRange > 0 && _nearestRepairDistLy.Value <= jumpRange;

            string stationLabel = !string.IsNullOrWhiteSpace(_nearestRepairStation)
                ? (_nearestRepairDistLy.HasValue
                    ? string.Create(CultureInfo.InvariantCulture, $"{_nearestRepairSystem} · {_nearestRepairStation} ({_nearestRepairDistLy.Value:0.0} Ly)")
                    : $"{_nearestRepairSystem} · {_nearestRepairStation}")
                : (spanshEnabled ? "Searching repair dock..." : "Enable Spansh for remote repair dock");

            string guidance = _active
                ? $"O2 {remainingDisplay} (Life Support {grade}) · Synth x{charges} ({iron} Fe / {nickel} Ni) · {stationLabel}"
                : $"Life Support {grade} ({remainingDisplay}) · O2 Synth x{charges} ({iron} Fe / {nickel} Ni)";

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
            SnapshotUpdated?.Invoke(next);
        return next;
    }

    private async Task RunCountdownLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(_lifetimeCts.Token).ConfigureAwait(false))
            {
                bool active;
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
        }
    }
}
