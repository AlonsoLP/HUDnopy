// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Exploration/PlanetaryNavigationAssistService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Synchronized surface Lat/Lon bearing navigator with voice callouts
//              and orbital approach Glide Helper / GPWS sink-rate cueing.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Combines synchronized planetary coordinate guidance (with optional voice bearing callouts)
/// and real-time orbital descent / Glide Helper instrument monitoring.
/// </summary>
public sealed class PlanetaryNavigationAssistService : IDisposable
{
    private static readonly double[] DistanceMilestonesMeters = [50_000, 10_000, 2_000, 500];
    private static readonly TimeSpan VoiceCalloutCooldown = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan GlideToneCooldown = TimeSpan.FromMilliseconds(2500);

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Lock _sync = new();

    private double? _targetLat;
    private double? _targetLon;
    private string _targetLabel = "";
    private volatile bool _hasTarget;

    private string _prevBody = "";
    private double _prevLat;
    private double _prevLon;
    private double _prevAlt;
    private double _prevRadius;
    private DateTimeOffset _prevSampleUtc;
    private double _emaVerticalMps;
    private double _emaHorizontalMps;

    private int _nextMilestoneIndex;
    private bool _announcedArrival;
    private DateTimeOffset _lastVoiceCalloutUtc;
    private bool _wasGliding;
    private DateTimeOffset _lastGlideToneUtc;

    private int _disposed;
    private volatile PlanetaryNavigationSnapshot _current = PlanetaryNavigationSnapshot.Empty;

    public PlanetaryNavigationSnapshot Current => _current;

    public event Action<PlanetaryNavigationSnapshot>? SnapshotUpdated;
    public event Action<string>? VoiceGuidanceRequested;
    public event Action<double, int>? GlideToneRequested;

    public PlanetaryNavigationAssistService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        Func<DateTimeOffset>? utcNowProvider = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _utcNow = utcNowProvider ?? (() => DateTimeOffset.UtcNow);
        _fileWatcher.StateUpdated += OnShipStateUpdated;
        EvaluateState(_fileWatcher.State);
    }

    public (bool Success, string Message) SetTarget(double latitude, double longitude, string? label = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Service disposed.");
        if (!double.IsFinite(latitude) || latitude < -90.0 || latitude > 90.0 ||
            !double.IsFinite(longitude) || longitude < -180.0 || longitude > 180.0)
        {
            string lang;
            lock (ConfigService.StateSyncRoot)
                lang = _configService.Current.InterfaceLanguage;
            return (false, SettingsTranslations.ForLanguage(lang)["navInvalidCoordinatesMsg"]);
        }

        lock (_sync)
        {
            _targetLat = Math.Round(latitude, 4);
            _targetLon = Math.Round(longitude, 4);
            _targetLabel = (label ?? "").Trim();
            _hasTarget = true;
            _nextMilestoneIndex = 0;
            _announcedArrival = false;
            _lastVoiceCalloutUtc = default;
        }

        var snap = EvaluateState(_fileWatcher.State);
        return (true, snap.SummaryText);
    }

    public void ClearTarget()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_sync)
        {
            _targetLat = null;
            _targetLon = null;
            _targetLabel = "";
            _hasTarget = false;
            _nextMilestoneIndex = 0;
            _announcedArrival = false;
        }

        EvaluateState(_fileWatcher.State);
    }

    public void RefreshConfig()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        EvaluateState(_fileWatcher.State);
    }

    public string BuildVoiceStatusSummary()
    {
        bool hideLocation;
        lock (ConfigService.StateSyncRoot)
        {
            var privacy = StreamerPrivacyService.CaptureSettings(_configService.Current);
            hideLocation = privacy.HideLocation &&
                                (StreamerPrivacyService.ShouldRedact(privacy, "tts") ||
                                 StreamerPrivacyService.ShouldRedact(privacy, "desktop"));
        }
        if (hideLocation)
            return "Surface navigation telemetry hidden by Streamer Privacy.";

        var snap = _current;
        if (!snap.HasSurfaceTelemetry)
            return "No surface telemetry active right now.";

        if (snap.HasTarget && snap.BearingDegrees is double brg && snap.TurnDeltaDegrees is double delta)
        {
            string turnCue = Math.Abs(delta) <= 4
                ? "on heading"
                : delta > 0
                    ? $"turn right {Math.Round(delta).ToString("0", CultureInfo.InvariantCulture)} degrees"
                    : $"turn left {Math.Round(Math.Abs(delta)).ToString("0", CultureInfo.InvariantCulture)} degrees";
            return $"Target bearing {SurfaceNavigationService.WrapHeadingDegrees(brg).ToString(CultureInfo.InvariantCulture)} degrees, distance {snap.DistanceDisplay}, {turnCue}. {snap.GlideAdvice}";
        }

        return $"{snap.GlideAdvice} Vertical speed {Math.Round(snap.VerticalSpeedMps).ToString(CultureInfo.InvariantCulture)} meters per second.";
    }

    public PlanetaryNavigationSnapshot EvaluateState(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is null)
            return _current;

        bool hasSurface = state.HasLatLong && double.IsFinite(state.Latitude) && double.IsFinite(state.Longitude);
        if (!hasSurface && !_hasTarget)
        {
            var prev = _current;
            var cfg = _configService.Current;
            if (!prev.HasSurfaceTelemetry && !prev.HasTarget &&
                prev.VoiceGuidanceEnabled == cfg.EnableSurfaceVoiceGuidance &&
                prev.GlideAudioEnabled == cfg.EnableGlideHelperAudio)
            {
                return prev;
            }
        }

        bool voiceEnabled;
        bool glideAudioEnabled;
        bool hideTtsLoc;
        lock (ConfigService.StateSyncRoot)
        {
            voiceEnabled = _configService.Current.EnableSurfaceVoiceGuidance;
            glideAudioEnabled = _configService.Current.EnableGlideHelperAudio;
            var privacy = StreamerPrivacyService.CaptureSettings(_configService.Current);
            hideTtsLoc = StreamerPrivacyService.ShouldRedact(privacy, "tts") && privacy.HideLocation;
        }

        bool isReplay = _fileWatcher.IsReplayMode;
        PlanetaryNavigationSnapshot prevSnapshot;
        PlanetaryNavigationSnapshot published;
        string? voiceMessage = null;
        (double Freq, int Ms)? toneCue = null;

        lock (_sync)
        {
            prevSnapshot = _current;
            bool hasTarget = _targetLat is double tLat && _targetLon is double tLon;

            if (!hasSurface && !hasTarget &&
                !prevSnapshot.HasSurfaceTelemetry && !prevSnapshot.HasTarget &&
                prevSnapshot.VoiceGuidanceEnabled == voiceEnabled &&
                prevSnapshot.GlideAudioEnabled == glideAudioEnabled)
            {
                return prevSnapshot;
            }

            DateTimeOffset now = _utcNow();

            double vertMps = 0;
            double horizMps = 0;
            if (hasSurface)
            {
                UpdateVelocityEstimateLocked(state, now);
                vertMps = _emaVerticalMps;
                horizMps = _emaHorizontalMps;
            }
            else
            {
                ResetVelocityLocked();
            }

            double? bearing = null;
            double? turnDelta = null;
            double? distM = null;
            string arrow = "";
            string tape = "";
            string distDisplay = "—";
            double? reqAngleDeg = null;

            double safeAlt = double.IsFinite(state.Altitude) ? state.Altitude : 0;
            if (hasTarget && hasSurface)
            {
                var sol = SurfaceNavigationService.Compute(
                    state.Latitude,
                    state.Longitude,
                    state.Heading,
                    _targetLat!.Value,
                    _targetLon!.Value,
                    state.PlanetRadius);

                bearing = Math.Round(sol.BearingDegrees, 1);
                turnDelta = Math.Round(sol.TurnDeltaDegrees, 1);
                distM = Math.Round(sol.DistanceMeters, 1);
                arrow = sol.SteeringArrow;
                tape = sol.CompassTape;
                distDisplay = SurfaceNavigationService.FormatDistance(sol.DistanceMeters);

                if (sol.DistanceMeters > 200 && safeAlt > 500)
                {
                    double req = Math.Atan2(safeAlt, sol.DistanceMeters) * (180.0 / Math.PI);
                    if (double.IsFinite(req))
                        reqAngleDeg = Math.Round(Math.Clamp(req, 0.0, 89.0), 1);
                }

                if (!isReplay && voiceEnabled && !hideTtsLoc && !state.Landed && !state.Docked)
                    voiceMessage = TryBuildVoiceCalloutLocked(sol, distDisplay, now);
            }

            double flightPathDeg = vertMps < -1.0 && (horizMps > 2.0 || vertMps < -10.0)
                ? Math.Round(Math.Atan2(-vertMps, Math.Max(1.0, horizMps)) * (180.0 / Math.PI), 1)
                : 0.0;

            var (phase, glideStatus, glideAdvice) = hasSurface
                ? ClassifyGlideStatus(
                    state.Supercruise,
                    state.GlideMode,
                    state.Landed,
                    safeAlt,
                    vertMps,
                    flightPathDeg,
                    reqAngleDeg)
                : ("idle", "off", "No surface telemetry");

            if (!isReplay && glideAudioEnabled && !hideTtsLoc && hasSurface && !state.Docked)
                toneCue = TrySelectGlideToneLocked(glideStatus, state.GlideMode, now);
            else
                _wasGliding = state.GlideMode;

            string targetName = string.IsNullOrWhiteSpace(_targetLabel) && hasTarget
                ? $"{_targetLat!.Value.ToString("0.00", CultureInfo.InvariantCulture)}°, {_targetLon!.Value.ToString("0.00", CultureInfo.InvariantCulture)}°"
                : _targetLabel;

            string summary = hasTarget
                ? (bearing.HasValue
                    ? $"{targetName}: BRG {SurfaceNavigationService.WrapHeadingDegrees(bearing.Value).ToString(CultureInfo.InvariantCulture)}° · {distDisplay}"
                    : $"Target locked: {targetName}")
                : (hasSurface ? glideAdvice : "No surface target");

            published = new PlanetaryNavigationSnapshot(
                hasTarget,
                _targetLat,
                _targetLon,
                _targetLabel,
                voiceEnabled,
                glideAudioEnabled,
                hasSurface,
                bearing,
                turnDelta,
                distM,
                arrow,
                tape,
                distDisplay,
                phase,
                Math.Round(vertMps, 1),
                Math.Round(horizMps, 1),
                flightPathDeg,
                reqAngleDeg,
                glideStatus,
                glideAdvice,
                summary);

            _current = published;
        }

        if (Volatile.Read(ref _disposed) != 0)
            return published;

        if (!Equals(prevSnapshot, published))
            PublishSnapshot(published);
        if (!string.IsNullOrWhiteSpace(voiceMessage))
            PublishVoiceGuidance(voiceMessage);
        if (toneCue is { } cue)
            PublishGlideTone(cue.Freq, cue.Ms);

        return published;
    }

    internal static (string Phase, string Status, string Advice) ClassifyGlideStatus(
        bool supercruise,
        bool glideMode,
        bool landed,
        double altitudeMeters,
        double verticalSpeedMps,
        double flightPathAngleDeg,
        double? requiredAngleDeg)
    {
        if (landed)
            return ("landed", "off", "Landed");

        double safeAlt = double.IsFinite(altitudeMeters) ? altitudeMeters : 0.0;
        double safeVspd = double.IsFinite(verticalSpeedMps) ? verticalSpeedMps : 0.0;
        double safeFpa = double.IsFinite(flightPathAngleDeg) ? flightPathAngleDeg : 0.0;
        double? safeReq = requiredAngleDeg is double r && double.IsFinite(r) ? r : null;

        if (glideMode)
            return ("glide", "glide-active", string.Create(CultureInfo.InvariantCulture, $"GLIDE ACTIVE ({safeFpa:0}°)"));

        if (supercruise && safeAlt is >= 25_000 and <= 500_000)
        {
            if (safeFpa > 54.0)
                return ("approach", "steep", string.Create(CultureInfo.InvariantCulture, $"TOO STEEP ({safeFpa:0}°) — Pitch up toward 35°–45°"));

            if (safeFpa >= 24.0 && safeFpa <= 50.0)
            {
                string reqSuffix = safeReq.HasValue ? string.Create(CultureInfo.InvariantCulture, $" · Req {safeReq.Value:0}°") : "";
                return ("approach", "optimal", string.Create(CultureInfo.InvariantCulture, $"ON GLIDESLOPE ({safeFpa:0}°{reqSuffix})"));
            }

            if (safeFpa > 1.0 && safeFpa < 18.0 &&
                (safeReq is null || safeReq.Value >= 18.0))
            {
                return ("approach", "shallow", string.Create(CultureInfo.InvariantCulture, $"SHALLOW ({safeFpa:0}°) — Nose down for Glide"));
            }

            return ("orbital", "off", safeReq.HasValue
                ? string.Create(CultureInfo.InvariantCulture, $"ORBITAL · Req {safeReq.Value:0}°")
                : "ORBITAL APPROACH");
        }

        if (!supercruise && !glideMode && safeAlt is > 5.0 and <= 2_500.0)
        {
            if (safeVspd < -45.0)
                return ("final", "sink-rate", string.Create(CultureInfo.InvariantCulture, $"SINK RATE ({Math.Abs(safeVspd):0} m/s) — Arrest descent"));
            return ("final", "optimal", string.Create(CultureInfo.InvariantCulture, $"FINAL DESCENT ({safeAlt:0} m · {safeVspd:0} m/s)"));
        }

        return ("idle", "off", "Standby");
    }

    private void PublishSnapshot(PlanetaryNavigationSnapshot snap)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(SnapshotUpdated))
        {
            try { handler(snap); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("PlanetaryNav", $"SnapshotUpdated subscriber failed: {ex.Message}"); }
        }
    }

    private void PublishVoiceGuidance(string message)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(VoiceGuidanceRequested))
        {
            try { handler(message); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("PlanetaryNav", $"VoiceGuidanceRequested subscriber failed: {ex.Message}"); }
        }
    }

    private void PublishGlideTone(double freq, int durationMs)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(GlideToneRequested))
        {
            try { handler(freq, durationMs); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("PlanetaryNav", $"GlideToneRequested subscriber failed: {ex.Message}"); }
        }
    }

    private void UpdateVelocityEstimateLocked(ShipState state, DateTimeOffset now)
    {
        string bodyKey = string.IsNullOrWhiteSpace(state.BodyName) ? state.CurrentSystem : state.BodyName;
        double radius = double.IsFinite(state.PlanetRadius) && state.PlanetRadius > 1000
            ? state.PlanetRadius
            : SurfaceNavigationService.DefaultPlanetRadiusMeters;

        double safeAlt = double.IsFinite(state.Altitude) ? state.Altitude : 0;

        if (_prevSampleUtc != default && string.Equals(_prevBody, bodyKey, StringComparison.OrdinalIgnoreCase))
        {
            double dt = (now - _prevSampleUtc).TotalSeconds;
            if (dt < 0)
            {
                // Backward clock step: reset EMA anchor instead of discarding indefinitely.
                _emaHorizontalMps = 0;
                _emaVerticalMps = 0;
            }
            else if (dt < 0.15)
            {
                // Preserve anchor sample so sub-150ms bursts accumulate a measurable delta.
                return;
            }
            else if (dt <= 6.0)
            {
                double baseRadius = _prevRadius > 1000 ? _prevRadius : radius;
                double effectiveRadius = baseRadius + Math.Max(0.0, (_prevAlt + safeAlt) * 0.5);
                double distStep = SurfaceNavigationService.CalculateDistanceMeters(
                    _prevLat, _prevLon, state.Latitude, state.Longitude,
                    effectiveRadius);
                double rawHoriz = distStep / dt;
                double rawVert = (safeAlt - _prevAlt) / dt;

                if (double.IsFinite(rawHoriz) && rawHoriz < 300_000 &&
                    double.IsFinite(rawVert) && Math.Abs(rawVert) < 300_000)
                {
                    const double alpha = 0.45;
                    _emaHorizontalMps = _emaHorizontalMps == 0 ? rawHoriz : (_emaHorizontalMps * (1.0 - alpha) + rawHoriz * alpha);
                    _emaVerticalMps = _emaVerticalMps == 0 ? rawVert : (_emaVerticalMps * (1.0 - alpha) + rawVert * alpha);
                }
            }
            else
            {
                _emaHorizontalMps = 0;
                _emaVerticalMps = 0;
            }
        }
        else
        {
            _emaHorizontalMps = 0;
            _emaVerticalMps = 0;
        }

        _prevBody = bodyKey;
        _prevLat = state.Latitude;
        _prevLon = state.Longitude;
        _prevAlt = safeAlt;
        _prevRadius = radius;
        _prevSampleUtc = now;
    }

    private void ResetVelocityLocked()
    {
        _prevSampleUtc = default;
        _emaHorizontalMps = 0;
        _emaVerticalMps = 0;
    }

    private string? TryBuildVoiceCalloutLocked(SurfaceNavigationSolution sol, string distDisplay, DateTimeOffset now)
    {
        if (sol.DistanceMeters <= 150.0)
        {
            if (!_announcedArrival)
            {
                _announcedArrival = true;
                _nextMilestoneIndex = DistanceMilestonesMeters.Length;
                _lastVoiceCalloutUtc = now;
                return "Arriving at surface target.";
            }
            return null;
        }

        bool crossedMilestone = false;
        while (_nextMilestoneIndex < DistanceMilestonesMeters.Length &&
               sol.DistanceMeters <= DistanceMilestonesMeters[_nextMilestoneIndex])
        {
            _nextMilestoneIndex++;
            crossedMilestone = true;
        }

        if (_lastVoiceCalloutUtc != default && now < _lastVoiceCalloutUtc)
            _lastVoiceCalloutUtc = default;

        if (crossedMilestone)
        {
            _lastVoiceCalloutUtc = now;
            return FormatVoiceCallout(sol, distDisplay);
        }

        if (_lastVoiceCalloutUtc == default ||
            (Math.Abs(sol.TurnDeltaDegrees) >= 18.0 && (now - _lastVoiceCalloutUtc) >= VoiceCalloutCooldown))
        {
            _lastVoiceCalloutUtc = now;
            return FormatVoiceCallout(sol, distDisplay, shortForm: true);
        }

        return null;
    }

    private static string FormatVoiceCallout(SurfaceNavigationSolution sol, string distDisplay, bool shortForm = false)
    {
        int brg = SurfaceNavigationService.WrapHeadingDegrees(sol.BearingDegrees);
        string steer = Math.Abs(sol.TurnDeltaDegrees) <= 6
            ? "on bearing"
            : sol.TurnDeltaDegrees > 0
                ? $"right {Math.Round(sol.TurnDeltaDegrees).ToString(CultureInfo.InvariantCulture)}"
                : $"left {Math.Round(Math.Abs(sol.TurnDeltaDegrees)).ToString(CultureInfo.InvariantCulture)}";
        return shortForm
            ? string.Create(CultureInfo.InvariantCulture, $"Target {distDisplay}, bearing {brg}, {steer}.")
            : string.Create(CultureInfo.InvariantCulture, $"{distDisplay} to target. Heading {brg} degrees, {steer}.");
    }

    private (double Freq, int Ms)? TrySelectGlideToneLocked(string glideStatus, bool glideMode, DateTimeOffset now)
    {
        bool enteredGlide = glideMode && !_wasGliding;
        _wasGliding = glideMode;

        if (enteredGlide)
        {
            _lastGlideToneUtc = now;
            return (880.0, 180);
        }

        if (_lastGlideToneUtc != default && now < _lastGlideToneUtc)
            _lastGlideToneUtc = default;

        if (_lastGlideToneUtc != default && (now - _lastGlideToneUtc) < GlideToneCooldown)
            return null;

        (double Freq, int Ms)? cue = glideStatus switch
        {
            "steep" => (1180.0, 140),
            "shallow" => (520.0, 120),
            "sink-rate" => (1420.0, 160),
            _ => null
        };

        if (cue is not null)
            _lastGlideToneUtc = now;

        return cue;
    }

    private void OnShipStateUpdated(ShipState state) => EvaluateState(state);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
    }
}
