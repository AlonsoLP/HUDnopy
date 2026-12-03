// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/CockpitRadioService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Spaceship Subspace Radio Receiver (NAudio MediaFoundationReader)
//              with real-time FFT spectrum, BiQuadFilter cabin DSP, synthesized
//              tuning squelch/Witchspace static, live ICY Now Playing metadata,
//              smooth COVAS/combat auto-ducking, presets, and sleep timer.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;
using NAudio.Dsp;
using NAudio.Wave;

namespace HUDnopy.Services;

/// <summary>
/// Live playback state snapshot shared between Desktop WPF and Web HUD.
/// </summary>
public sealed record RadioStatusSnapshot(
    bool IsPlaying,
    string StationId,
    string StationName,
    int VolumePercent,
    bool IsDucked,
    string StatusMessage,
    string FrequencyMhz = "101.4",
    string NowPlaying = "",
    string DspMode = "hifi",
    string SignalState = "standby",
    int SleepTimerRemainingMinutes = 0,
    bool IsFavorite = false);

/// <summary>
/// Streams Elite Dangerous community radio stations and space ambient channels with
/// spaceship transceiver features: real-time FFT spectrum, cabin/subspace DSP EQ,
/// synthesized squelch static, ICY Now Playing metadata, smooth ducking, presets,
/// auto-reconnect, Witchspace static, and sleep timer.
/// </summary>
public sealed partial class CockpitRadioService : IDisposable
{
    public static readonly IReadOnlyList<RadioStationItem> BuiltInStations = new[]
    {
        // Elite Dangerous Community Stations
        new RadioStationItem
        {
            Id = "sidewinder",
            Name = "Radio Sidewinder",
            StreamUrl = "https://radiosidewinder.out.airtime.pro/radiosidewinder_a",
            Genre = "Elite Dangerous Sci-Fi & GalNet News"
        },
        new RadioStationItem
        {
            Id = "lave",
            Name = "Lave Radio",
            StreamUrl = "https://stream.laveradio.com/laveradio.mp3",
            Genre = "Elite Community Talk & Sci-Fi Music"
        },
        new RadioStationItem
        {
            Id = "hutton",
            Name = "Hutton Orbital Radio",
            StreamUrl = "https://stream.zeno.fm/4d27t19r9k8uv",
            Genre = "For the Mug! 24/7 Truckers"
        },

        // Space Exploration, NASA Comms & Deep Ambient
        new RadioStationItem
        {
            Id = "somafm-missioncontrol",
            Name = "SomaFM · Mission Control (NASA)",
            StreamUrl = "https://ice2.somafm.com/missioncontrol-128-mp3",
            Genre = "Live/Historical NASA Audio + Space Ambient"
        },
        new RadioStationItem
        {
            Id = "somafm-deepspaceone",
            Name = "SomaFM · Deep Space One",
            StreamUrl = "https://ice2.somafm.com/deepspaceone-128-mp3",
            Genre = "Deep Space Exploration Ambient"
        },
        new RadioStationItem
        {
            Id = "somafm-spacestation",
            Name = "SomaFM · Space Station Soma",
            StreamUrl = "https://ice2.somafm.com/spacestation-128-mp3",
            Genre = "Orbital Mid-Tempo & Spaced-Out Electronica"
        },
        new RadioStationItem
        {
            Id = "somafm-synphaera",
            Name = "SomaFM · Synphaera Space",
            StreamUrl = "https://ice2.somafm.com/synphaera-128-mp3",
            Genre = "Modern Cosmic Synths & Exosphere Ambient"
        },
        new RadioStationItem
        {
            Id = "somafm-dronezone",
            Name = "SomaFM · Drone Zone",
            StreamUrl = "https://ice2.somafm.com/dronezone-128-mp3",
            Genre = "Atmospheric Minimalist Space Drone"
        },
        new RadioStationItem
        {
            Id = "somafm-darkzone",
            Name = "SomaFM · Dark Zone (The Abyss)",
            StreamUrl = "https://ice2.somafm.com/darkzone-128-mp3",
            Genre = "Deep Black-Hole & Thargoid Sector Ambient"
        },
        new RadioStationItem
        {
            Id = "ambient-sleeping-pill",
            Name = "Ambient Sleeping Pill",
            StreamUrl = "https://radio.stereoscenic.com/asp-s",
            Genre = "Serene Long-Range Exploration Ambient"
        },
        new RadioStationItem
        {
            Id = "stereoscenic-modern",
            Name = "Arecibo · Modern Ambient",
            StreamUrl = "https://radio.stereoscenic.com/mod-s",
            Genre = "Modern Deep-Space Soundscapes"
        },

        // Synthwave, Cyberpunk & Sci-Fi Electronic
        new RadioStationItem
        {
            Id = "nightride-fm",
            Name = "Nightride FM · Synthwave",
            StreamUrl = "https://stream.nightride.fm/nightride.mp3",
            Genre = "80s Retrowave & Outrun Space Cruise"
        },
        new RadioStationItem
        {
            Id = "nightride-chillsynth",
            Name = "Nightride FM · ChillSynth",
            StreamUrl = "https://stream.nightride.fm/chillsynth.mp3",
            Genre = "Chill Synthwave & Supercruise Vibes"
        },
        new RadioStationItem
        {
            Id = "nightride-datawave",
            Name = "Nightride FM · Datawave",
            StreamUrl = "https://stream.nightride.fm/datawave.mp3",
            Genre = "Cyberpunk & Hacker-Grid Electronica"
        },
        new RadioStationItem
        {
            Id = "nightride-darksynth",
            Name = "Nightride FM · DarkSynth (Combat)",
            StreamUrl = "https://stream.nightride.fm/darksynth.mp3",
            Genre = "Heavy Sci-Fi DarkSynth for Bounty Hunting"
        },
        new RadioStationItem
        {
            Id = "somafm-defcon",
            Name = "SomaFM · DEF CON Radio",
            StreamUrl = "https://ice2.somafm.com/defcon-128-mp3",
            Genre = "Tactical Hacker & Ops Electronica"
        },
        new RadioStationItem
        {
            Id = "somafm-vaporwaves",
            Name = "SomaFM · Vaporwaves",
            StreamUrl = "https://ice2.somafm.com/vaporwaves-128-mp3",
            Genre = "Retro-Futuristic Orbital Synth"
        },
        new RadioStationItem
        {
            Id = "somafm-groove",
            Name = "SomaFM · Groove Salad",
            StreamUrl = "https://ice2.somafm.com/groovesalad-128-mp3",
            Genre = "Downtempo Lounge for Station Docking"
        },
        new RadioStationItem
        {
            Id = "somafm-secretagent",
            Name = "SomaFM · Secret Agent",
            StreamUrl = "https://ice2.somafm.com/secretagent-128-mp3",
            Genre = "Smuggling & Covert Ops Soundtrack"
        },
        new RadioStationItem
        {
            Id = "somafm-metal",
            Name = "SomaFM · Metal Detector (AX/CZ)",
            StreamUrl = "https://ice2.somafm.com/metal-128-mp3",
            Genre = "Heavy Metal for Conflict Zones & Thargoids"
        },
        new RadioStationItem
        {
            Id = "somafm-cliqhop",
            Name = "SomaFM · cliqhop idm",
            StreamUrl = "https://ice2.somafm.com/cliqhop-128-mp3",
            Genre = "Glitch & Sci-Fi IDM Beats"
        }
    };

    [GeneratedRegex(@"StreamTitle='(.*?)'(?:;|$)", RegexOptions.IgnoreCase)]
    private static partial Regex IcyTitleRegex();
    private static readonly HttpClient IcyHttp = new() { Timeout = TimeSpan.FromSeconds(8) };

    private readonly ConfigService _configService;
    private readonly object _sync = new();
    private MediaFoundationReader? _reader;
    private RadioDspSampleProvider? _dspProvider;
    private IWavePlayer? _output;
    private CancellationTokenSource? _connectCts;
    private CancellationTokenSource? _icyCts;
    private System.Threading.Timer? _sleepTimer;
    private DateTimeOffset? _sleepEndsAtUtc;
    private bool _isPlaying;
    private bool _speechDucked;
    private bool _combatDucked;
    private int _reconnectAttempts;
    private string _currentStationId;
    private string _currentStationName = "";
    private string _nowPlaying = "";
    private string _signalState = "standby";
    private string _statusMessage = "Standby";
    private bool _disposed;

    public event Action<RadioStatusSnapshot>? StatusChanged;

    public CockpitRadioService(ConfigService configService)
    {
        _configService = configService;
        _currentStationId = string.IsNullOrWhiteSpace(configService.Current.RadioLastStationId)
            ? BuiltInStations[0].Id
            : configService.Current.RadioLastStationId;
        var st = GetAllStations().FirstOrDefault(s => string.Equals(s.Id, _currentStationId, StringComparison.OrdinalIgnoreCase)) ?? BuiltInStations[0];
        _currentStationName = st.Name;
    }

    public IReadOnlyList<RadioStationItem> GetAllStations()
    {
        var list = new List<RadioStationItem>(BuiltInStations);
        if (_configService.Current.CustomRadioStations is { Count: > 0 } custom)
        {
            foreach (var st in custom)
            {
                if (!string.IsNullOrWhiteSpace(st.Name) && IsValidStreamUrl(st.StreamUrl))
                    list.Add(st);
            }
        }
        return list;
    }

    /// <summary>
    /// Returns up to 6 favorite preset channels for quick-access spaceship tuner buttons (CH 1..6).
    /// </summary>
    public IReadOnlyList<RadioStationItem> GetPresetStations()
    {
        var all = GetAllStations();
        var favIds = _configService.Current.RadioFavoriteIds ?? new List<string>();
        var presets = new List<RadioStationItem>(6);
        foreach (string id in favIds)
        {
            var match = all.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
            if (match is not null && !presets.Any(p => string.Equals(p.Id, match.Id, StringComparison.OrdinalIgnoreCase)))
                presets.Add(match);
            if (presets.Count >= 6)
                break;
        }
        foreach (var st in all)
        {
            if (presets.Count >= 6)
                break;
            if (!presets.Any(p => string.Equals(p.Id, st.Id, StringComparison.OrdinalIgnoreCase)))
                presets.Add(st);
        }
        return presets;
    }

    /// <summary>
    /// Computes a deterministic spaceship subspace frequency (MHz) for any station.
    /// </summary>
    public string GetFrequencyMhz(string? stationId)
    {
        var all = GetAllStations();
        int idx = 0;
        for (int i = 0; i < all.Count; i++)
        {
            if (string.Equals(all[i].Id, stationId, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                break;
            }
        }
        double freq = 101.4 + (idx * 3.4);
        return freq.ToString("0.0", CultureInfo.InvariantCulture);
    }

    public bool IsFavorite(string? stationId) =>
        !string.IsNullOrWhiteSpace(stationId) &&
        (_configService.Current.RadioFavoriteIds?.Any(id => string.Equals(id, stationId, StringComparison.OrdinalIgnoreCase)) ?? false);

    public bool ToggleFavorite(string? stationId)
    {
        bool nowFav;
        lock (_sync)
        {
            string id = string.IsNullOrWhiteSpace(stationId) ? _currentStationId : stationId.Trim();
            if (string.IsNullOrWhiteSpace(id))
                return false;

            var updated = new List<string>(_configService.Current.RadioFavoriteIds ?? new List<string>());
            int existing = updated.FindIndex(x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0)
            {
                updated.RemoveAt(existing);
                nowFav = false;
            }
            else
            {
                updated.Insert(0, id);
                if (updated.Count > 12)
                    updated.RemoveAt(updated.Count - 1);
                nowFav = true;
            }
            _configService.Current.RadioFavoriteIds = updated;
        }
        _configService.Save();
        NotifyStatus();
        return nowFav;
    }

    /// <summary>
    /// Returns the latest 24 real-time audio spectrum bands (0..1) from NAudio FFT, or null if idle.
    /// </summary>
    public float[]? GetSpectrumBands()
    {
        lock (_sync)
            return _isPlaying ? _dspProvider?.GetSpectrumSnapshot() : null;
    }

    public RadioStatusSnapshot GetStatus()
    {
        lock (_sync)
        {
            int sleepRem = 0;
            if (_sleepEndsAtUtc is DateTimeOffset endUtc)
                sleepRem = Math.Max(0, (int)Math.Ceiling((endUtc - DateTimeOffset.UtcNow).TotalMinutes));

            return new RadioStatusSnapshot(
                _isPlaying,
                _currentStationId,
                _currentStationName,
                Math.Clamp(_configService.Current.RadioVolumePercent, 0, 100),
                IsEffectivelyDuckedLocked(),
                _statusMessage,
                GetFrequencyMhz(_currentStationId),
                _nowPlaying,
                NormalizeDspMode(_configService.Current.RadioDspMode),
                _signalState,
                sleepRem,
                IsFavorite(_currentStationId));
        }
    }

    public static bool IsValidStreamUrl(string? url) =>
        Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) &&
        (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);

    public static string NormalizeDspMode(string? mode) =>
        (mode ?? "hifi").Trim().ToLowerInvariant() switch
        {
            "cockpit" => "cockpit",
            "comms" or "subspace" => "comms",
            _ => "hifi"
        };

    public async Task<(bool Success, string Message)> PlayNextAsync()
    {
        var all = GetAllStations();
        if (all.Count == 0) return (false, "No stations.");
        int idx = 0;
        for (int i = 0; i < all.Count; i++)
            if (string.Equals(all[i].Id, _currentStationId, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
        var next = all[(idx + 1) % all.Count];
        return await PlayAsync(next.Id);
    }

    public async Task<(bool Success, string Message)> PlayPreviousAsync()
    {
        var all = GetAllStations();
        if (all.Count == 0) return (false, "No stations.");
        int idx = 0;
        for (int i = 0; i < all.Count; i++)
            if (string.Equals(all[i].Id, _currentStationId, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
        var prev = all[(idx - 1 + all.Count) % all.Count];
        return await PlayAsync(prev.Id);
    }

    /// <summary>
    /// Handles built-in virtual Control Deck actions for the spaceship radio receiver.
    /// </summary>
    public async Task<(bool Handled, bool Success, string Message)> TryHandleDeckActionAsync(string? actionId)
    {
        switch ((actionId ?? "").Trim())
        {
            case "RadioPlayStop":
                if (GetStatus().IsPlaying)
                {
                    Stop();
                    return (true, true, "Radio stopped");
                }
                else
                {
                    var (ok, msg) = await PlayAsync();
                    return (true, ok, msg);
                }
            case "RadioNextStation":
            {
                var (ok, msg) = await PlayNextAsync();
                return (true, ok, msg);
            }
            case "RadioPrevStation":
            {
                var (ok, msg) = await PlayPreviousAsync();
                return (true, ok, msg);
            }
            case "RadioVolumeUp":
            {
                int next = Math.Clamp(_configService.Current.RadioVolumePercent + 10, 0, 100);
                SetVolumePercent(next);
                _configService.Save();
                return (true, true, $"Radio volume {next}%");
            }
            case "RadioVolumeDown":
            {
                int next = Math.Clamp(_configService.Current.RadioVolumePercent - 10, 0, 100);
                SetVolumePercent(next);
                _configService.Save();
                return (true, true, $"Radio volume {next}%");
            }
            default:
                return (false, false, "");
        }
    }

    public Task<(bool Success, string Message)> PlayAsync(string? stationId = null) =>
        PlayCoreAsync(stationId, isReconnect: false);

    private async Task<(bool Success, string Message)> PlayCoreAsync(string? stationId, bool isReconnect)
    {
        if (_disposed)
            return (false, "Radio service disposed.");

        var stations = GetAllStations();
        string targetId = string.IsNullOrWhiteSpace(stationId) ? _currentStationId : stationId.Trim();
        var station = stations.FirstOrDefault(s => string.Equals(s.Id, targetId, StringComparison.OrdinalIgnoreCase))
                      ?? stations[0];

        StopInternal(notify: false, preserveSleepTimer: true);

        CancellationTokenSource cts;
        CancellationToken connectToken;
        lock (_sync)
        {
            if (_disposed)
                return (false, "Radio service disposed.");
            try { _connectCts?.Cancel(); } catch { }
            _connectCts?.Dispose();
            _connectCts = new CancellationTokenSource();
            cts = _connectCts;
            connectToken = cts.Token;
            _currentStationId = station.Id;
            _currentStationName = station.Name;
            _nowPlaying = "";
            if (!isReconnect)
                _reconnectAttempts = 0;
            _signalState = isReconnect ? "reconnecting" : "connecting";
            _statusMessage = isReconnect ? $"Reconnecting {station.Name}..." : $"Tuning {GetFrequencyMhz(station.Id)} MHz · {station.Name}...";
        }
        _configService.Current.RadioLastStationId = station.Id;
        _configService.Save();
        NotifyStatus();

        try
        {
            string dspMode = NormalizeDspMode(_configService.Current.RadioDspMode);
            bool squelch = _configService.Current.RadioSquelchEnabled;
            string outDeviceId = _configService.Current.AudioRadioOutputDeviceId;
            float initialGain = ComputeEffectiveGain(_configService.Current, IsEffectivelyDuckedSnapshot());

            var (reader, dsp, output) = await Task.Run(() =>
            {
                connectToken.ThrowIfCancellationRequested();
                MediaFoundationReader? mf = null;
                NAudio.Wave.IWavePlayer? wo = null;
                try
                {
                    mf = new MediaFoundationReader(station.StreamUrl);
                    var sp = new RadioDspSampleProvider(mf.ToSampleProvider(), dspMode, initialGain, squelch ? 300 : 0);
                    wo = AudioPlaybackHelper.CreateOutputPlayer(latencyMs: 90, deviceId: outDeviceId);
                    wo.Init(sp);
                    return (mf, sp, wo);
                }
                catch
                {
                    try { wo?.Dispose(); } catch { }
                    try { mf?.Dispose(); } catch { }
                    throw;
                }
            }, connectToken);

            CancellationToken icyToken;
            bool aborted = false;
            lock (_sync)
            {
                if (_disposed || connectToken.IsCancellationRequested || !ReferenceEquals(_connectCts, cts))
                {
                    aborted = true;
                    icyToken = CancellationToken.None;
                }
                else
                {
                    _reader = reader;
                    _dspProvider = dsp;
                    _output = output;
                    _isPlaying = true;
                    _reconnectAttempts = 0;
                    _signalState = "locked";
                    _statusMessage = string.IsNullOrWhiteSpace(station.Genre)
                        ? $"♪ {station.Name}"
                        : $"♪ {station.Name} — {station.Genre}";
                    ApplyEffectiveVolumeLocked();
                    output.PlaybackStopped += (_, args) => OnOutputPlaybackStopped(output, station.Id, station.Name, args.Exception);
                    _output.Play();

                    try { _icyCts?.Cancel(); } catch { }
                    _icyCts?.Dispose();
                    _icyCts = new CancellationTokenSource();
                    icyToken = _icyCts.Token;
                }
            }

            if (aborted)
            {
                try { output.Dispose(); } catch { }
                try { reader.Dispose(); } catch { }
                return (false, "Cancelled.");
            }

            StartIcyMetadataLoop(station.Id, station.StreamUrl, icyToken);
            NotifyStatus();
            return (true, $"Playing {station.Name}");
        }
        catch (OperationCanceledException)
        {
            return (false, "Cancelled.");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("CockpitRadioService", $"Stream error ({station.Name}): {ex.Message}");
            bool scheduleNextReconnect = false;
            int nextAttempt = 0;
            long reconnectGen = 0;
            lock (_sync)
            {
                if (ReferenceEquals(_connectCts, cts))
                {
                    _isPlaying = false;
                    if (isReconnect && !_disposed && _reconnectAttempts < 3)
                    {
                        _reconnectAttempts++;
                        nextAttempt = _reconnectAttempts;
                        reconnectGen = Volatile.Read(ref _sessionGeneration);
                        scheduleNextReconnect = true;
                        _signalState = "reconnecting";
                        _statusMessage = $"Signal lost ({station.Name}) · Reconnecting {nextAttempt}/3...";
                    }
                    else
                    {
                        _signalState = "error";
                        _statusMessage = $"Signal lost: {station.Name}";
                    }
                }
            }
            NotifyStatus();
            if (scheduleNextReconnect)
                ScheduleReconnectAttempt(station.Id, station.Name, nextAttempt, reconnectGen);
            return (false, $"Could not connect to {station.Name}: {ex.Message}");
        }
    }

    public void Stop() => StopInternal(notify: true, preserveSleepTimer: false);

    public void SetVolumePercent(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        _configService.Current.RadioVolumePercent = clamped;
        lock (_sync)
            ApplyEffectiveVolumeLocked();
        NotifyStatus();
    }

    public void SetDspMode(string mode)
    {
        string norm = NormalizeDspMode(mode);
        _configService.Current.RadioDspMode = norm;
        _configService.Save();
        lock (_sync)
            _dspProvider?.SetDspMode(norm);
        NotifyStatus();
    }

    /// <summary>
    /// Temporarily attenuates radio volume to 25% while COVAS or alert speech is active.
    /// </summary>
    public void SetDucked(bool ducked)
    {
        bool changed;
        lock (_sync)
        {
            bool prev = IsEffectivelyDuckedLocked();
            _speechDucked = ducked;
            bool next = IsEffectivelyDuckedLocked();
            changed = prev != next;
            if (changed)
                ApplyEffectiveVolumeLocked();
        }
        if (changed)
            NotifyStatus();
    }

    /// <summary>
    /// Temporarily attenuates radio volume during combat/interdiction when enabled.
    /// </summary>
    public void SetCombatDucked(bool combatDucked)
    {
        bool changed;
        lock (_sync)
        {
            bool prev = IsEffectivelyDuckedLocked();
            _combatDucked = combatDucked;
            bool next = IsEffectivelyDuckedLocked();
            changed = prev != next;
            if (changed)
                ApplyEffectiveVolumeLocked();
        }
        if (changed)
            NotifyStatus();
    }

    /// <summary>
    /// Triggers a brief subspace static interference burst during hyperspace (Witchspace) transitions.
    /// </summary>
    public void TriggerWitchspaceStatic()
    {
        if (!_configService.Current.RadioWitchspaceStaticEnabled)
            return;
        lock (_sync)
        {
            if (_isPlaying)
                _dspProvider?.TriggerStaticBurst(340);
        }
    }

    private long _sessionGeneration;
    private long _sleepTimerGeneration;

    /// <summary>
    /// Sets or clears an automatic playback sleep timer (in minutes; 0 disables).
    /// </summary>
    public void SetSleepTimerMinutes(int minutes)
    {
        int clamped = Math.Clamp(minutes, 0, 240);
        System.Threading.Timer? oldTimer;
        lock (_sync)
        {
            oldTimer = _sleepTimer;
            _sleepTimer = null;
            long timerGen = ++_sleepTimerGeneration;
            if (_disposed || clamped <= 0)
            {
                _sleepEndsAtUtc = null;
            }
            else
            {
                _sleepEndsAtUtc = DateTimeOffset.UtcNow.AddMinutes(clamped);
                _sleepTimer = new System.Threading.Timer(_ =>
                {
                    if (_disposed || Volatile.Read(ref _sleepTimerGeneration) != timerGen)
                        return;
                    try
                    {
                        StopInternal(notify: true, preserveSleepTimer: false);
                    }
                    catch (Exception ex)
                    {
                        AppDiagnosticsLogger.Warn("CockpitRadioService", $"Sleep timer stop failed: {ex.Message}");
                    }
                }, null, TimeSpan.FromMinutes(clamped), Timeout.InfiniteTimeSpan);
            }
        }
        oldTimer?.Dispose();
        NotifyStatus();
    }

    internal static float ComputeEffectiveGain(int volumePercent, bool isDucked)
    {
        float baseGain = Math.Clamp(volumePercent, 0, 100) / 100f;
        return isDucked ? baseGain * 0.25f : baseGain;
    }

    internal static float ComputeEffectiveGain(AppConfig cfg, bool isDucked)
    {
        float baseGain = AudioPlaybackHelper.ComputeChannelGain(cfg, "radio");
        return isDucked ? baseGain * 0.25f : baseGain;
    }

    /// <summary>
    /// Recomputes live playback gain when Master Volume or Radio Mute changes in the mixer.
    /// </summary>
    public void RefreshMixerGain()
    {
        lock (_sync)
            ApplyEffectiveVolumeLocked();
        NotifyStatus();
    }

    /// <summary>
    /// Recomputes ducking gain immediately when Auto-Duck or Combat-Duck settings change.
    /// </summary>
    public void RefreshDuckingState() => RefreshMixerGain();

    private bool IsEffectivelyDuckedLocked() =>
        (_speechDucked && _configService.Current.RadioAutoDuckEnabled) ||
        (_combatDucked && _configService.Current.RadioCombatDuckEnabled);

    private bool IsEffectivelyDuckedSnapshot()
    {
        lock (_sync) return IsEffectivelyDuckedLocked();
    }

    private void ApplyEffectiveVolumeLocked()
    {
        float target = ComputeEffectiveGain(_configService.Current, IsEffectivelyDuckedLocked());
        _dspProvider?.SetTargetGain(target);
    }

    private void StartIcyMetadataLoop(string stationId, string streamUrl, CancellationToken ct)
    {
        _ = Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    string? title = await FetchIcyNowPlayingAsync(streamUrl, ct).ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(title))
                    {
                        bool updated = false;
                        lock (_sync)
                        {
                            if (_isPlaying && string.Equals(_currentStationId, stationId, StringComparison.OrdinalIgnoreCase) &&
                                !string.Equals(_nowPlaying, title, StringComparison.Ordinal))
                            {
                                _nowPlaying = title;
                                updated = true;
                            }
                        }
                        if (updated)
                            NotifyStatus();
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch
                {
                    // Non-fatal: some streams do not expose ICY metadata or experience transient HTTP timeouts
                }

                try { await Task.Delay(TimeSpan.FromSeconds(22), ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }
        }, ct);
    }

    internal static string ParseIcyMetadataTitle(string rawMetadata)
    {
        if (string.IsNullOrWhiteSpace(rawMetadata))
            return "";
        var match = IcyTitleRegex().Match(rawMetadata);
        if (!match.Success)
            return "";
        string title = match.Groups[1].Value.Trim();
        return title.Length > 120 ? title[..120].TrimEnd() + "…" : title;
    }

    private static async Task<string?> FetchIcyNowPlayingAsync(string streamUrl, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, streamUrl);
        req.Headers.TryAddWithoutValidation("Icy-MetaData", "1");
        req.Headers.TryAddWithoutValidation("User-Agent", "HUDnopy/0.5 (Subspace Radio)");

        using var resp = await IcyHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!resp.IsSuccessStatusCode)
            return null;

        if (!resp.Headers.TryGetValues("icy-metaint", out var metaVals) ||
            !int.TryParse(metaVals.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int metaInt) ||
            metaInt <= 0 || metaInt > 262144)
            return null;

        await using var stream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        byte[] skipBuf = new byte[Math.Min(8192, metaInt)];
        int remaining = metaInt;
        while (remaining > 0)
        {
            int n = await stream.ReadAsync(skipBuf.AsMemory(0, Math.Min(skipBuf.Length, remaining)), ct).ConfigureAwait(false);
            if (n <= 0) return null;
            remaining -= n;
        }

        byte[] lenBuf = new byte[1];
        if (await stream.ReadAsync(lenBuf.AsMemory(0, 1), ct).ConfigureAwait(false) != 1)
            return null;

        int metaLen = lenBuf[0] * 16;
        if (metaLen <= 0 || metaLen > 4096)
            return null;

        byte[] metaBuf = new byte[metaLen];
        int readTotal = 0;
        while (readTotal < metaLen)
        {
            int n = await stream.ReadAsync(metaBuf.AsMemory(readTotal, metaLen - readTotal), ct).ConfigureAwait(false);
            if (n <= 0) break;
            readTotal += n;
        }

        string raw = Encoding.UTF8.GetString(metaBuf, 0, readTotal).TrimEnd('\0');
        return ParseIcyMetadataTitle(raw);
    }

    private void StopInternal(bool notify, bool preserveSleepTimer)
    {
        CancellationTokenSource? connectCts;
        CancellationTokenSource? icyCts;
        System.Threading.Timer? sleepTimer = null;
        IWavePlayer? output;
        MediaFoundationReader? reader;

        lock (_sync)
        {
            Interlocked.Increment(ref _sessionGeneration);
            connectCts = _connectCts;
            _connectCts = null;

            icyCts = _icyCts;
            _icyCts = null;

            if (!preserveSleepTimer)
            {
                Interlocked.Increment(ref _sleepTimerGeneration);
                sleepTimer = _sleepTimer;
                _sleepTimer = null;
                _sleepEndsAtUtc = null;
            }

            output = _output;
            _output = null;
            _dspProvider = null;

            reader = _reader;
            _reader = null;

            _isPlaying = false;
            _nowPlaying = "";
            _signalState = "standby";
            _statusMessage = "Standby";
        }

        try { connectCts?.Cancel(); } catch { }
        try { connectCts?.Dispose(); } catch { }
        try { icyCts?.Cancel(); } catch { }
        try { icyCts?.Dispose(); } catch { }
        try { sleepTimer?.Dispose(); } catch { }
        try { output?.Stop(); } catch { }
        try { output?.Dispose(); } catch { }
        try { reader?.Dispose(); } catch { }

        if (notify)
            NotifyStatus();
    }

    private void OnOutputPlaybackStopped(IWavePlayer sourceOutput, string stationId, string stationName, Exception? error)
    {
        bool shouldReconnect = false;
        int attempt = 0;
        long reconnectGen = 0;
        CancellationTokenSource? deadIcyCts = null;
        IWavePlayer? deadOutput = null;
        MediaFoundationReader? deadReader = null;

        lock (_sync)
        {
            if (!ReferenceEquals(_output, sourceOutput) || !_isPlaying || _disposed)
                return;

            _isPlaying = false;
            if (_reconnectAttempts < 3)
            {
                _reconnectAttempts++;
                attempt = _reconnectAttempts;
                shouldReconnect = true;
                reconnectGen = Volatile.Read(ref _sessionGeneration);
                _signalState = "reconnecting";
                _statusMessage = $"Signal lost ({stationName}) · Reconnecting {attempt}/3...";
            }
            else
            {
                deadIcyCts = _icyCts;
                _icyCts = null;
                deadOutput = _output;
                _output = null;
                _dspProvider = null;
                deadReader = _reader;
                _reader = null;
                _signalState = "error";
                _statusMessage = error is not null ? $"Stream lost: {stationName}" : $"Stream ended: {stationName}";
            }
        }

        if (deadIcyCts is not null || deadOutput is not null || deadReader is not null)
        {
            // Offload NAudio output/reader disposal off the PlaybackStopped thread to avoid self-joining
            _ = Task.Run(() =>
            {
                if (deadIcyCts is not null)
                {
                    try { deadIcyCts.Cancel(); } catch { }
                    try { deadIcyCts.Dispose(); } catch { }
                }
                if (deadOutput is not null)
                    try { deadOutput.Dispose(); } catch { }
                if (deadReader is not null)
                    try { deadReader.Dispose(); } catch { }
            });
        }

        if (error is not null)
            AppDiagnosticsLogger.Warn("CockpitRadioService", $"Stream playback stopped ({stationName}): {error.Message}");
        NotifyStatus();

        if (shouldReconnect)
            ScheduleReconnectAttempt(stationId, stationName, attempt, reconnectGen);
    }

    private void ScheduleReconnectAttempt(string stationId, string stationName, int attempt, long reconnectGen)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2 * attempt)).ConfigureAwait(false);
                if (!_disposed && Volatile.Read(ref _sessionGeneration) == reconnectGen)
                    await PlayCoreAsync(stationId, isReconnect: true).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppDiagnosticsLogger.Warn("CockpitRadioService", $"Stream reconnect attempt {attempt} failed ({stationName}): {ex.Message}");
            }
        });
    }

    private void NotifyStatus() => StatusChanged?.Invoke(GetStatus());

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
        }
        StopInternal(notify: false, preserveSleepTimer: false);
    }

    /// <summary>
    /// NAudio ISampleProvider that applies spaceship cabin/subspace BiQuadFilter EQ,
    /// smooth volume/ducking ramping, synthesized squelch/Witchspace static bursts,
    /// and real-time 24-band FFT spectrum analysis.
    /// </summary>
    internal sealed class RadioDspSampleProvider : ISampleProvider
    {
        private const int FftSize = 512;
        private const int FftM = 9; // 2^9 = 512
        private const int BandCount = 24;

        private readonly ISampleProvider _source;
        private readonly int _channels;
        private readonly int _sampleRate;
        private readonly object _dspLock = new();
        private readonly Complex[] _fftBuf = new Complex[FftSize];
        private readonly float[] _bands = new float[BandCount];
        private readonly Random _rng = new();

        private BiQuadFilter[] _hpFilters = Array.Empty<BiQuadFilter>();
        private BiQuadFilter[] _lpFilters = Array.Empty<BiQuadFilter>();
        private BiQuadFilter[] _shelfFilters = Array.Empty<BiQuadFilter>();
        private string _dspMode = "hifi";
        private float _currentGain;
        private float _targetGain;
        private int _staticSamplesRemaining;
        private int _staticTotalSamples;
        private int _fftPos;
        private double _phase;

        public WaveFormat WaveFormat => _source.WaveFormat;

        public RadioDspSampleProvider(ISampleProvider source, string dspMode, float initialGain, int initialSquelchMs)
        {
            _source = source;
            _channels = Math.Max(1, source.WaveFormat.Channels);
            _sampleRate = Math.Max(8000, source.WaveFormat.SampleRate);
            _currentGain = initialGain;
            _targetGain = initialGain;
            SetDspMode(dspMode);
            if (initialSquelchMs > 0)
                TriggerStaticBurst(initialSquelchMs);
        }

        public void SetTargetGain(float gain)
        {
            lock (_dspLock)
                _targetGain = Math.Clamp(gain, 0f, 1f);
        }

        public void TriggerStaticBurst(int durationMs)
        {
            lock (_dspLock)
            {
                int samples = (int)(_sampleRate * (Math.Clamp(durationMs, 80, 1200) / 1000.0)) * _channels;
                _staticSamplesRemaining = samples;
                _staticTotalSamples = Math.Max(1, samples);
            }
        }

        public void SetDspMode(string mode)
        {
            lock (_dspLock)
            {
                _dspMode = NormalizeDspMode(mode);
                _hpFilters = new BiQuadFilter[_channels];
                _lpFilters = new BiQuadFilter[_channels];
                _shelfFilters = new BiQuadFilter[_channels];
                float maxCutoff = _sampleRate * 0.45f;
                for (int c = 0; c < _channels; c++)
                {
                    if (_dspMode == "comms")
                    {
                        _hpFilters[c] = BiQuadFilter.HighPassFilter(_sampleRate, MathF.Min(360f, maxCutoff * 0.5f), 0.8f);
                        _lpFilters[c] = BiQuadFilter.LowPassFilter(_sampleRate, MathF.Min(3100f, maxCutoff), 0.8f);
                        _shelfFilters[c] = BiQuadFilter.PeakingEQ(_sampleRate, MathF.Min(1400f, maxCutoff), 1.2f, 3.5f);
                    }
                    else if (_dspMode == "cockpit")
                    {
                        _hpFilters[c] = BiQuadFilter.HighPassFilter(_sampleRate, MathF.Min(55f, maxCutoff * 0.5f), 0.7f);
                        _lpFilters[c] = BiQuadFilter.LowPassFilter(_sampleRate, MathF.Min(14500f, maxCutoff), 0.7f);
                        _shelfFilters[c] = BiQuadFilter.LowShelf(_sampleRate, MathF.Min(160f, maxCutoff * 0.5f), 0.8f, 3.0f);
                    }
                }
            }
        }

        public float[] GetSpectrumSnapshot()
        {
            lock (_dspLock)
                return (float[])_bands.Clone();
        }

        public int Read(Span<float> buffer)
        {
            int read = _source.Read(buffer);
            if (read > 0)
                ProcessSamples(buffer[..read]);
            return read;
        }

        private void ProcessSamples(Span<float> span)
        {
            lock (_dspLock)
            {
                // ~250ms smooth ramp per sample
                float gainStep = 1.0f / Math.Max(1f, _sampleRate * 0.25f * _channels);

                for (int i = 0; i < span.Length; i++)
                {
                    int ch = i % _channels;
                    float sample = span[i];
                    if (!float.IsFinite(sample))
                        sample = 0f;

                    // 1. Apply cabin/comms BiQuadFilter DSP
                    if (_dspMode != "hifi" && ch < _hpFilters.Length)
                    {
                        sample = _hpFilters[ch].Transform(sample);
                        sample = _lpFilters[ch].Transform(sample);
                        sample = _shelfFilters[ch].Transform(sample);
                        if (!float.IsFinite(sample))
                            sample = 0f;
                        if (_dspMode == "comms")
                            sample = MathF.Tanh(sample * 1.35f) * 0.85f;
                    }

                    // 2. Mix synthesized squelch / Witchspace static burst if active
                    if (_staticSamplesRemaining > 0)
                    {
                        float env = _staticSamplesRemaining / (float)_staticTotalSamples;
                        float noise = ((float)_rng.NextDouble() * 2f - 1f) * 0.28f;
                        _phase += 2.0 * Math.PI * 1050.0 / (_sampleRate * _channels);
                        float carrier = (float)Math.Sin(_phase) * 0.04f;
                        sample = sample * (1f - env * 0.75f) + (noise + carrier) * env;
                        _staticSamplesRemaining--;
                    }

                    if (!float.IsFinite(sample))
                        sample = 0f;

                    // 3. Capture pre-fader sample for FFT so visualizer stays lively at any volume
                    float fftSample = sample;

                    // 4. Smooth gain ramp (volume + COVAS/combat ducking)
                    if (_currentGain < _targetGain)
                        _currentGain = Math.Min(_targetGain, _currentGain + gainStep);
                    else if (_currentGain > _targetGain)
                        _currentGain = Math.Max(_targetGain, _currentGain - gainStep);

                    sample *= _currentGain;
                    span[i] = sample;

                    // 5. Feed mono pre-fader channel into 512-point Hann-windowed FFT
                    if (ch == 0)
                    {
                        float win = 0.5f * (1f - MathF.Cos(2f * MathF.PI * _fftPos / (FftSize - 1)));
                        _fftBuf[_fftPos].X = fftSample * win;
                        _fftBuf[_fftPos].Y = 0;
                        _fftPos++;
                        if (_fftPos >= FftSize)
                        {
                            _fftPos = 0;
                            ComputeBandsLocked();
                        }
                    }
                }
            }
        }

        private void ComputeBandsLocked()
        {
            FastFourierTransform.FFT(true, FftM, _fftBuf);
            // Cap at ~13.5 kHz because 128 kbps MP3 streams low-pass above ~15 kHz
            int usableMaxBin = Math.Clamp((int)(13500.0 * FftSize / _sampleRate), 32, FftSize / 2);
            const double minFreqBin = 1.0;
            double logRatio = Math.Log(usableMaxBin / minFreqBin);

            for (int b = 0; b < BandCount; b++)
            {
                int bStart = Math.Clamp((int)Math.Round(minFreqBin * Math.Exp(logRatio * b / BandCount)), 1, usableMaxBin - 1);
                int bEnd = Math.Clamp((int)Math.Round(minFreqBin * Math.Exp(logRatio * (b + 1) / BandCount)), bStart + 1, usableMaxBin);

                double sumSq = 0.0;
                int count = 0;
                for (int k = bStart; k < bEnd; k++)
                {
                    double mag = Math.Sqrt(_fftBuf[k].X * _fftBuf[k].X + _fftBuf[k].Y * _fftBuf[k].Y);
                    sumSq += mag * mag;
                    count++;
                }
                double rms = count > 0 ? Math.Sqrt(sumSq / count) : 0.0;

                // Convert to dB and apply +0..+16 dB treble tilt to compensate pink-noise 1/f music roll-off
                double db = 20.0 * Math.Log10(rms + 1e-6);
                double trebleTiltDb = 16.0 * (b / (double)(BandCount - 1));
                double adjustedDb = db + trebleTiltDb;

                // Map [-54 dB .. -12 dB] -> [0.0 .. 1.0]
                float norm = double.IsFinite(adjustedDb) ? (float)Math.Clamp((adjustedDb + 54.0) / 42.0, 0.0, 1.0) : 0f;
                // Snappy attack, smooth gravity decay
                _bands[b] = norm > _bands[b]
                    ? _bands[b] * 0.30f + norm * 0.70f
                    : _bands[b] * 0.76f + norm * 0.24f;
            }
        }
    }
}
