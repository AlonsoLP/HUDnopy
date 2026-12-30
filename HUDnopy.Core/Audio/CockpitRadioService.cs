// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Audio/CockpitRadioService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Spaceship Subspace Radio Receiver (NAudio MediaFoundationReader)
//              with real-time FFT spectrum, BiQuadFilter cabin DSP, synthesized
//              tuning squelch/Witchspace static, live ICY Now Playing metadata,
//              smooth COVAS/combat auto-ducking, presets, and sleep timer.
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Abstractions;
using HUDnopy.Localization;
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
    private static readonly SocketsHttpHandler RadioHttpHandler = new()
    {
        AllowAutoRedirect = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromSeconds(6),
        ConnectCallback = async (context, cancellationToken) =>
        {
            IPAddress[] addresses = await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken).ConfigureAwait(false);
            Exception? lastConnectException = null;
            foreach (var addr in addresses)
            {
                if (HttpClientHeaderDefaults.IsForbiddenIpAddress(addr))
                    continue;

                var socket = new Socket(addr.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                try
                {
                    await socket.ConnectAsync(new IPEndPoint(addr, context.DnsEndPoint.Port), cancellationToken).ConfigureAwait(false);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    socket.Dispose();
                    throw;
                }
                catch (Exception ex)
                {
                    socket.Dispose();
                    lastConnectException = ex;
                }
            }

            if (lastConnectException is not null)
                throw lastConnectException;
            throw new HttpRequestException($"Blocked forbidden or unresolvable radio host '{context.DnsEndPoint.Host}'.");
        }
    };
    private static readonly HttpClient IcyHttp = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(10), RadioHttpHandler);

    private readonly ConfigService _configService;
    private readonly Lock _sync = new();
    private WaveStream? _reader;
    private RadioDspSampleProvider? _dspProvider;
    private IWavePlayer? _output;
    private CancellationTokenSource? _connectCts;
    private CancellationTokenSource? _icyCts;
    private System.Threading.Timer? _sleepTimer;
    private DateTimeOffset? _sleepEndsAtUtc;
    private bool _isPlaying;
    private bool _speechDucked;
    private volatile bool _combatDucked;
    private int _reconnectAttempts;
    private string _currentStationId;
    private string _currentStationName = "";
    private string _currentFrequencyMhz = "101.4";
    private string _nowPlaying = "";
    private string _signalState = "standby";
    private string _statusMessage = "Standby";
    private string _autoContextCandidate = "";
    private string _lastAppliedAutoContextKey = "";
    private string _lastEvaluatedContextKey = "";
    private DateTimeOffset _autoContextCandidateSinceUtc = DateTimeOffset.MinValue;
    private DateTimeOffset _lastAutoContextSwitchUtc = DateTimeOffset.MinValue;
    private int _autoContextSwitching;
    private volatile bool _disposed;

    internal const double AutoContextHysteresisSeconds = 12.0;
    internal const double AutoContextCooldownSeconds = 20.0;

    /// <summary>Bypasses the 12 s stability hysteresis and 20 s cooldown during unit tests.</summary>
    internal bool BypassAutoContextHysteresisForTests { get; set; }

    /// <summary>Optional hook overriding <see cref="PlayAsync"/> during deterministic offline tests.</summary>
    internal Func<string, Task>? AutoSwitchOverrideForTests { get; set; }

    /// <summary>Allows unit tests to mark the radio as actively playing without opening a stream.</summary>
    internal void SetPlayingForTests(bool isPlaying, string? stationId = null, string? signalState = null)
    {
        lock (_sync)
        {
            _isPlaying = isPlaying;
            if (signalState is not null)
                _signalState = signalState;
            else if (!isPlaying)
                _signalState = "standby";
            if (!isPlaying && _signalState is not ("connecting" or "reconnecting"))
                _lastAppliedAutoContextKey = "";
            if (!string.IsNullOrWhiteSpace(stationId))
                _currentStationId = stationId;
        }
    }

    /// <summary>
    /// Classifies live ship state into one of the three Auto-DJ radio contexts:
    /// <c>combat</c>, <c>docked</c>, or <c>exploration</c>.
    /// </summary>
    public static string ResolveContextKey(ShipState state, bool inCombatNow = false)
    {
        if (inCombatNow ||
            state.IsInDanger ||
            state.BeingInterdicted ||
            (state.InMainShip && state.HardpointsDeployed && !state.Supercruise && !state.Docked))
        {
            return "combat";
        }
        return state.Docked ? "docked" : "exploration";
    }

    /// <summary>
    /// Evaluates contextual Auto-DJ station switching. Strictly opt-in and never starts
    /// playback when the radio is stopped. Enforces a 12 s stability hysteresis and 20 s cooldown,
    /// and never reverts a manual station pick until the game context actually changes.
    /// </summary>
    public void EvaluateTelemetryContext(ShipState? state, DateTimeOffset nowUtc, bool inCombatNow = false)
    {
        if (_disposed || state is null || !state.IsGameDetected || !state.HasStatusTelemetry)
            return;

        bool enabled;
        string explorationId, combatId, dockedId;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            enabled = cfg.RadioAutoContextEnabled;
            explorationId = cfg.RadioContextExplorationStationId;
            combatId = cfg.RadioContextCombatStationId;
            dockedId = cfg.RadioContextDockedStationId;
        }

        string contextKey = ResolveContextKey(state, inCombatNow || _combatDucked);
        bool shouldSwitch = false;
        long capturedGeneration = 0;
        string targetStationOut = "";
        lock (_sync)
        {
            _lastEvaluatedContextKey = contextKey;

            if (!enabled)
            {
                _autoContextCandidate = "";
                _lastAppliedAutoContextKey = "";
                _autoContextCandidateSinceUtc = DateTimeOffset.MinValue;
                return;
            }

            if (!_isPlaying)
            {
                if (_signalState is not ("connecting" or "reconnecting"))
                {
                    _autoContextCandidate = "";
                    _lastAppliedAutoContextKey = "";
                    _autoContextCandidateSinceUtc = DateTimeOffset.MinValue;
                }
                return;
            }

            string targetStationId = contextKey switch
            {
                "combat" => combatId,
                "docked" => dockedId,
                _ => explorationId
            };

            if (string.IsNullOrWhiteSpace(targetStationId))
                return;

            // Do not override a manual station selection while the commander remains in the same context.
            if (string.Equals(_lastAppliedAutoContextKey, contextKey, StringComparison.Ordinal))
            {
                _autoContextCandidate = contextKey;
                _autoContextCandidateSinceUtc = nowUtc;
                return;
            }

            if (string.Equals(_currentStationId, targetStationId, StringComparison.OrdinalIgnoreCase))
            {
                _lastAppliedAutoContextKey = contextKey;
                _autoContextCandidate = contextKey;
                _autoContextCandidateSinceUtc = nowUtc;
                return;
            }

            if (!string.Equals(_autoContextCandidate, contextKey, StringComparison.Ordinal))
            {
                _autoContextCandidate = contextKey;
                _autoContextCandidateSinceUtc = nowUtc;
                if (!BypassAutoContextHysteresisForTests)
                    return;
            }

            if (!BypassAutoContextHysteresisForTests)
            {
                if ((nowUtc - _autoContextCandidateSinceUtc).TotalSeconds < AutoContextHysteresisSeconds)
                    return;
                if ((nowUtc - _lastAutoContextSwitchUtc).TotalSeconds < AutoContextCooldownSeconds)
                    return;
            }

            if (Interlocked.CompareExchange(ref _autoContextSwitching, 1, 0) != 0)
                return;

            _lastAutoContextSwitchUtc = nowUtc;
            _lastAppliedAutoContextKey = contextKey;
            capturedGeneration = Volatile.Read(ref _sessionGeneration);
            targetStationOut = targetStationId;
            shouldSwitch = true;
        }

        if (!shouldSwitch)
            return;

        if (AutoSwitchOverrideForTests is { } hook)
        {
            try
            {
                lock (_sync)
                {
                    if (!_isPlaying || Volatile.Read(ref _sessionGeneration) != capturedGeneration)
                        return;
                    _currentStationId = targetStationOut;
                }
                _ = hook(targetStationOut);
            }
            finally
            {
                Interlocked.Exchange(ref _autoContextSwitching, 0);
            }
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (_disposed)
                    return;
                // Abort if the user pressed Stop or manually changed station after releasing _sync.
                lock (_sync)
                {
                    if (!_isPlaying || Volatile.Read(ref _sessionGeneration) != capturedGeneration)
                        return;
                }
                await PlayCoreAsync(targetStationOut, isReconnect: false, isAutoContext: true, expectedGeneration: capturedGeneration).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("CockpitRadio", $"Auto-context switch to '{targetStationOut}' failed: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _autoContextSwitching, 0);
            }
        });
    }

    public event Action<RadioStatusSnapshot>? StatusChanged;

    public CockpitRadioService(ConfigService configService)
    {
        _configService = configService;
        string lastStationId;
        lock (ConfigService.StateSyncRoot)
            lastStationId = configService.Current.RadioLastStationId;
        _currentStationId = string.IsNullOrWhiteSpace(lastStationId)
            ? BuiltInStations[0].Id
            : lastStationId;
        var st = GetAllStations().FirstOrDefault(s => string.Equals(s.Id, _currentStationId, StringComparison.OrdinalIgnoreCase)) ?? BuiltInStations[0];
        _currentStationName = st.Name;
        _currentFrequencyMhz = GetFrequencyMhz(_currentStationId);
    }

    public IReadOnlyList<RadioStationItem> GetAllStations()
    {
        var list = new List<RadioStationItem>(BuiltInStations);
        lock (ConfigService.StateSyncRoot)
        {
            if (_configService.Current.CustomRadioStations is { Count: > 0 } custom)
            {
                foreach (var st in custom)
                {
                    if (!string.IsNullOrWhiteSpace(st.Name) && IsValidStreamUrl(st.StreamUrl))
                        list.Add(st);
                }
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
        string[] favIds;
        lock (ConfigService.StateSyncRoot)
        {
            favIds = _configService.Current.RadioFavoriteIds?.ToArray() ?? Array.Empty<string>();
        }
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
    /// Selects the active radio station without initiating playback when stopped.
    /// </summary>
    public bool SelectStation(string? stationId)
    {
        if (_disposed || string.IsNullOrWhiteSpace(stationId))
            return false;

        var stations = GetAllStations();
        var station = stations.FirstOrDefault(s => string.Equals(s.Id, stationId.Trim(), StringComparison.OrdinalIgnoreCase));
        if (station is null)
            return false;

        CancellationTokenSource? pendingConnectCts;
        string computedFreq = GetFrequencyMhz(station.Id);
        lock (_sync)
        {
            if (_isPlaying)
                return false;

            Interlocked.Increment(ref _sessionGeneration);
            pendingConnectCts = _connectCts;
            _connectCts = null;
            _currentStationId = station.Id;
            _currentStationName = station.Name;
            _currentFrequencyMhz = computedFreq;
            if (_signalState is "standby" or "connecting" or "reconnecting" or "error")
            {
                _signalState = "standby";
                _statusMessage = $"{computedFreq} MHz · {station.Name}";
            }
        }
        if (pendingConnectCts is not null)
        {
            try { pendingConnectCts.Cancel(); } catch { }
        }
        lock (ConfigService.StateSyncRoot)
            _configService.Current.RadioLastStationId = station.Id;
        _configService.Save();
        NotifyStatus();
        return true;
    }

    /// <summary>
    /// Computes a deterministic spaceship subspace frequency (MHz) for any station.
    /// </summary>
    public string GetFrequencyMhz(string? stationId)
    {
        int idx = 0;
        for (int i = 0; i < BuiltInStations.Count; i++)
        {
            if (string.Equals(BuiltInStations[i].Id, stationId, StringComparison.OrdinalIgnoreCase))
            {
                idx = i;
                double freqBuiltIn = 101.4 + (idx * 3.4);
                return freqBuiltIn.ToString("0.0", CultureInfo.InvariantCulture);
            }
        }

        lock (ConfigService.StateSyncRoot)
        {
            if (_configService.Current.CustomRadioStations is { Count: > 0 } custom)
            {
                int customIdx = 0;
                foreach (var st in custom)
                {
                    if (!string.IsNullOrWhiteSpace(st.Name) && IsValidStreamUrl(st.StreamUrl))
                    {
                        if (string.Equals(st.Id, stationId, StringComparison.OrdinalIgnoreCase))
                        {
                            idx = BuiltInStations.Count + customIdx;
                            break;
                        }
                        customIdx++;
                    }
                }
            }
        }

        double freq = 101.4 + (idx * 3.4);
        return freq.ToString("0.0", CultureInfo.InvariantCulture);
    }

    private static bool IsFavoriteInList(List<string>? favorites, string? stationId)
    {
        if (favorites is null || favorites.Count == 0 || string.IsNullOrWhiteSpace(stationId))
            return false;
        for (int i = 0; i < favorites.Count; i++)
        {
            if (string.Equals(favorites[i], stationId, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public bool IsFavorite(string? stationId)
    {
        if (string.IsNullOrWhiteSpace(stationId))
            return false;
        lock (ConfigService.StateSyncRoot)
            return IsFavoriteInList(_configService.Current.RadioFavoriteIds, stationId);
    }

    public bool ToggleFavorite(string? stationId)
    {
        string id;
        if (string.IsNullOrWhiteSpace(stationId))
        {
            lock (_sync)
                id = _currentStationId;
        }
        else
        {
            id = stationId.Trim();
        }
        if (string.IsNullOrWhiteSpace(id))
            return false;

        bool nowFav;
        lock (ConfigService.StateSyncRoot)
        {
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
        RadioDspSampleProvider? dsp;
        lock (_sync)
            dsp = _isPlaying ? _dspProvider : null;
        return dsp?.GetSpectrumSnapshot();
    }

    private string Loc(string key) =>
        SettingsTranslations.ForLanguage(_configService.Current.InterfaceLanguage)[key];

    private string LocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, Loc(key), args);

    public RadioStatusSnapshot GetStatus()
    {
        bool isPlaying;
        string stationId;
        string stationName;
        bool speechDucked;
        bool combatDucked;
        string statusMessage;
        string frequencyMhz;
        string nowPlaying;
        string signalState;
        int sleepRem = 0;

        lock (_sync)
        {
            if (_sleepEndsAtUtc is DateTimeOffset endUtc)
                sleepRem = Math.Max(0, (int)Math.Ceiling((endUtc - DateTimeOffset.UtcNow).TotalMinutes));

            isPlaying = _isPlaying;
            stationId = _currentStationId;
            stationName = _currentStationName;
            speechDucked = _speechDucked;
            combatDucked = _combatDucked;
            statusMessage = _statusMessage;
            frequencyMhz = _currentFrequencyMhz;
            nowPlaying = _nowPlaying;
            signalState = _signalState;
        }

        RadioConfigSnapshot cfgSnap;
        bool isFavorite;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            cfgSnap = CaptureRadioConfigSnapshot(cfg);
            isFavorite = IsFavoriteInList(cfg.RadioFavoriteIds, stationId);
        }

        if (string.Equals(signalState, "standby", StringComparison.Ordinal))
            statusMessage = Loc("radioStandbyMsg");

        bool isDucked = (speechDucked && cfgSnap.AutoDuckEnabled) || (combatDucked && cfgSnap.CombatDuckEnabled);
        return new RadioStatusSnapshot(
            isPlaying,
            stationId,
            stationName,
            cfgSnap.VolumePercent,
            isDucked,
            statusMessage,
            frequencyMhz,
            nowPlaying,
            cfgSnap.DspMode,
            signalState,
            sleepRem,
            isFavorite);
    }

    public static bool IsValidStreamUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
            return false;

        string trimmed = url.Trim();
        foreach (char c in trimmed)
        {
            if (char.IsControl(c))
                return false;
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp)
            return false;
        if (!string.IsNullOrEmpty(uri.UserInfo))
            return false;
        if (string.IsNullOrWhiteSpace(uri.Host))
            return false;

        if (uri.IsLoopback ||
            uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            return false;

        if (IPAddress.TryParse(uri.Host.Trim('[', ']'), out var ip) && HttpClientHeaderDefaults.IsForbiddenIpAddress(ip))
            return false;

        return true;
    }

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
        if (all.Count == 0) return (false, Loc("radioNoStationsMsg"));
        string curId;
        lock (_sync)
            curId = _currentStationId;
        int idx = 0;
        for (int i = 0; i < all.Count; i++)
            if (string.Equals(all[i].Id, curId, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
        var next = all[(idx + 1) % all.Count];
        return await PlayAsync(next.Id);
    }

    public async Task<(bool Success, string Message)> PlayPreviousAsync()
    {
        var all = GetAllStations();
        if (all.Count == 0) return (false, Loc("radioNoStationsMsg"));
        string curId;
        lock (_sync)
            curId = _currentStationId;
        int idx = 0;
        for (int i = 0; i < all.Count; i++)
            if (string.Equals(all[i].Id, curId, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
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
            {
                var radioSt = GetStatus();
                if (radioSt.IsPlaying || radioSt.SignalState is "connecting" or "reconnecting")
                {
                    Stop();
                    return (true, true, Loc("radioStoppedMsg"));
                }
                else
                {
                    var (ok, msg) = await PlayAsync();
                    return (true, ok, msg);
                }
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
                int next;
                lock (ConfigService.StateSyncRoot)
                    next = Math.Clamp(_configService.Current.RadioVolumePercent + 10, 0, 100);
                SetVolumePercent(next);
                _configService.Save();
                return (true, true, LocFmt("radioVolumeFmt", next));
            }
            case "RadioVolumeDown":
            {
                int next;
                lock (ConfigService.StateSyncRoot)
                    next = Math.Clamp(_configService.Current.RadioVolumePercent - 10, 0, 100);
                SetVolumePercent(next);
                _configService.Save();
                return (true, true, LocFmt("radioVolumeFmt", next));
            }
            default:
                return (false, false, "");
        }
    }

    public Task<(bool Success, string Message)> PlayAsync(string? stationId = null) =>
        PlayCoreAsync(stationId, isReconnect: false, isAutoContext: false, expectedGeneration: null);

    private async Task<(bool Success, string Message)> PlayCoreAsync(string? stationId, bool isReconnect, bool isAutoContext = false, long? expectedGeneration = null)
    {
        if (_disposed)
            return (false, "Radio service disposed.");
        if (!AudioPlaybackHelper.IsLocalOutputSupported)
            return (false, Loc("radioNoLocalOutputMsg"));
        if (!AudioPlaybackHelper.IsRadioStreamDecoderSupported)
            return (false, Loc("radioNoDecoderMsg"));

        if ((isAutoContext || isReconnect) && expectedGeneration.HasValue)
        {
            lock (_sync)
            {
                if (Volatile.Read(ref _sessionGeneration) != expectedGeneration.Value || (isAutoContext && !_isPlaying))
                    return (false, isAutoContext ? "Auto-DJ switch superseded." : "Radio reconnect superseded.");
            }
        }

        var stations = GetAllStations();
        string curId;
        lock (_sync)
            curId = _currentStationId;
        string targetId = string.IsNullOrWhiteSpace(stationId) ? curId : stationId.Trim();
        var station = stations.FirstOrDefault(s => string.Equals(s.Id, targetId, StringComparison.OrdinalIgnoreCase))
                      ?? stations[0];
        string trimmedUrl = station.StreamUrl.Trim();
        if (!IsValidStreamUrl(trimmedUrl))
            return (false, LocFmt("radioInvalidUrlFmt", station.Name));

        string computedFreq = GetFrequencyMhz(station.Id);

        CancellationTokenSource? prevConnectCts;
        CancellationTokenSource? oldIcyCts;
        IWavePlayer? prevOutput;
        WaveStream? prevReader;
        CancellationTokenSource cts = new();
        CancellationToken connectToken = cts.Token;
        lock (_sync)
        {
            if (_disposed)
            {
                cts.Dispose();
                return (false, "Radio service disposed.");
            }
            if (expectedGeneration.HasValue &&
                (Volatile.Read(ref _sessionGeneration) != expectedGeneration.Value || (isAutoContext && !_isPlaying)))
            {
                cts.Dispose();
                return (false, isAutoContext ? "Auto-DJ switch superseded." : "Radio reconnect superseded.");
            }

            // Atomically claim the next session generation while capturing prior resources for lock-free teardown.
            Interlocked.Increment(ref _sessionGeneration);
            prevConnectCts = _connectCts;
            _connectCts = cts;
            oldIcyCts = _icyCts;
            _icyCts = null;
            prevOutput = _output;
            _output = null;
            _dspProvider = null;
            prevReader = _reader;
            _reader = null;
            _isPlaying = false;

            if (!isReconnect && !isAutoContext && !string.IsNullOrEmpty(_lastEvaluatedContextKey))
            {
                _lastAppliedAutoContextKey = _lastEvaluatedContextKey;
                _autoContextCandidate = _lastEvaluatedContextKey;
            }
            _currentStationId = station.Id;
            _currentStationName = station.Name;
            _currentFrequencyMhz = computedFreq;
            _nowPlaying = "";
            if (!isReconnect)
                _reconnectAttempts = 0;
            _signalState = isReconnect ? "reconnecting" : "connecting";
            _statusMessage = isReconnect ? LocFmt("radioReconnectingFmt", station.Name) : LocFmt("radioTuningFmt", computedFreq, station.Name);
        }
        try { prevConnectCts?.Cancel(); } catch { }
        try { oldIcyCts?.Cancel(); } catch { }
        try { (prevReader as IAbortableWaveStream)?.Abort(); } catch { }
        try { prevOutput?.Stop(); } catch { }
        try { prevOutput?.Dispose(); } catch { }
        try { prevReader?.Dispose(); } catch { }
        if (!isAutoContext && !isReconnect)
        {
            lock (ConfigService.StateSyncRoot)
                _configService.Current.RadioLastStationId = station.Id;
            _configService.Save();
        }
        NotifyStatus();

        try
        {
            var cfgSnap = ReadRadioConfigSnapshot();
            string dspMode = cfgSnap.DspMode;
            bool squelch = cfgSnap.SquelchEnabled;
            string outDeviceId = cfgSnap.OutputDeviceId;
            float initialGain = ComputeEffectiveGain(cfgSnap.BaseChannelGain, IsEffectivelyDuckedSnapshot(cfgSnap));

            // Pre-flight async HTTP reachability & redirect validation so unresponsive hosts fail cleanly without pinning MediaFoundationReader.
            // On non-Windows hosts (e.g. Linux ffmpeg pipe:0), keep the validated response stream open so the decoder never touches the network.
            string resolvedStreamUrl = trimmedUrl;
            HttpResponseMessage? streamResponse = null;
            Stream? validatedHttpStream = null;
            bool ownershipTransferred = false;
            try
            {
                using (var preflightCts = CancellationTokenSource.CreateLinkedTokenSource(connectToken))
                {
                    preflightCts.CancelAfter(TimeSpan.FromSeconds(8));
                    var (preflightResp, finalUrl) = await SendWithValidatedRedirectsAsync(trimmedUrl, requestIcyMeta: false, preflightCts.Token).ConfigureAwait(false);
                    if (preflightResp is null || !preflightResp.IsSuccessStatusCode)
                    {
                        int statusCode = (int?)preflightResp?.StatusCode ?? 0;
                        preflightResp?.Dispose();
                        throw new HttpRequestException($"Stream unavailable (HTTP {statusCode}).");
                    }

                    resolvedStreamUrl = finalUrl;
                    if (OperatingSystem.IsWindows())
                    {
                        preflightResp.Dispose();
                    }
                    else
                    {
                        streamResponse = preflightResp;
                        validatedHttpStream = await streamResponse.Content.ReadAsStreamAsync(connectToken).ConfigureAwait(false);
                    }
                }

                var (reader, dsp, output) = await Task.Run(() =>
                {
                    connectToken.ThrowIfCancellationRequested();
                    return CreateRadioPipeline(resolvedStreamUrl, dspMode, initialGain, squelch, outDeviceId, validatedHttpStream, streamResponse);
                }, connectToken).ConfigureAwait(false);
                ownershipTransferred = true;

                var postConnectCfg = ReadRadioConfigSnapshot();
                CancellationTokenSource? newIcyCts = null;
                CancellationTokenSource? prevIcyCts = null;
                bool aborted = false;
                bool startingPlayback = true;
                bool earlyStopped = false;
                Exception? earlyStopEx = null;
                lock (_sync)
                {
                    if (_disposed || connectToken.IsCancellationRequested || !ReferenceEquals(_connectCts, cts))
                    {
                        aborted = true;
                    }
                    else
                    {
                        _reader = reader;
                        _dspProvider = dsp;
                        _output = output;
                        _isPlaying = false;
                        _reconnectAttempts = 0;
                        _signalState = "locked";
                        _statusMessage = string.IsNullOrWhiteSpace(station.Genre)
                            ? $"♪ {station.Name}"
                            : $"♪ {station.Name} — {station.Genre}";
                        ApplyEffectiveVolumeLocked(postConnectCfg);
                        output.PlaybackStopped += (_, args) =>
                        {
                            try
                            {
                                lock (_sync)
                                {
                                    if (startingPlayback && ReferenceEquals(_output, output))
                                    {
                                        earlyStopped = true;
                                        earlyStopEx = args.Exception;
                                        return;
                                    }
                                }
                                OnOutputPlaybackStopped(output, station.Id, station.Name, args.Exception);
                            }
                            catch (Exception ex) when (!AppDiagnosticsLogger.IsCorruptedStateException(ex))
                            {
                                AppDiagnosticsLogger.Error("CockpitRadio", "PlaybackStopped handler failed.", ex);
                            }
                        };

                        prevIcyCts = _icyCts;
                        newIcyCts = new CancellationTokenSource();
                        _icyCts = newIcyCts;
                    }
                }

                if (prevIcyCts is not null)
                {
                    try { prevIcyCts.Cancel(); } catch { }
                }

                if (aborted)
                {
                    try { (reader as IAbortableWaveStream)?.Abort(); } catch { }
                    try { output.Dispose(); } catch { }
                    try { reader.Dispose(); } catch { }
                    return (false, "Cancelled.");
                }

                try
                {
                    output.Play();
                }
                catch
                {
                    bool concurrentCancel = _disposed || connectToken.IsCancellationRequested;
                    bool ownedCatchCleanup = false;
                    bool ownedIcy = false;
                    lock (_sync)
                    {
                        startingPlayback = false;
                        if (ReferenceEquals(_output, output))
                        {
                            _output = null;
                            _dspProvider = null;
                            _reader = null;
                            _isPlaying = false;
                            ownedCatchCleanup = true;
                        }
                        if (newIcyCts is not null && ReferenceEquals(_icyCts, newIcyCts))
                        {
                            _icyCts = null;
                            ownedIcy = true;
                        }
                    }
                    if (ownedIcy && newIcyCts is not null)
                    {
                        try { newIcyCts.Cancel(); } catch { }
                        newIcyCts.Dispose();
                    }
                    if (ownedCatchCleanup)
                    {
                        try { (reader as IAbortableWaveStream)?.Abort(); } catch { }
                        try { output.Dispose(); } catch { }
                        try { reader.Dispose(); } catch { }
                    }
                    if (concurrentCancel)
                        return (false, "Cancelled.");
                    throw;
                }

                bool handleEarlyStop = false;
                Exception? capturedEarlyStopEx = null;
                bool stillActive;
                bool ownedCleanup = false;
                lock (_sync)
                {
                    startingPlayback = false;
                    stillActive = ReferenceEquals(_output, output) && !_disposed && !connectToken.IsCancellationRequested;
                    if (stillActive)
                    {
                        _isPlaying = true;
                        if (earlyStopped)
                        {
                            handleEarlyStop = true;
                            capturedEarlyStopEx = earlyStopEx;
                        }
                    }
                    else
                    {
                        if (ReferenceEquals(_output, output))
                        {
                            _output = null;
                            _dspProvider = null;
                            _reader = null;
                            _isPlaying = false;
                            ownedCleanup = true;
                        }
                        if (newIcyCts is not null && ReferenceEquals(_icyCts, newIcyCts))
                            _icyCts = null;
                    }
                }

                if (!stillActive)
                {
                    try { newIcyCts?.Cancel(); } catch { }
                    try { newIcyCts?.Dispose(); } catch { }
                    if (ownedCleanup)
                    {
                        try { (reader as IAbortableWaveStream)?.Abort(); } catch { }
                        try { output.Dispose(); } catch { }
                        try { reader.Dispose(); } catch { }
                    }
                    return (false, "Cancelled.");
                }

                if (handleEarlyStop)
                {
                    OnOutputPlaybackStopped(output, station.Id, station.Name, capturedEarlyStopEx);
                    try { newIcyCts?.Dispose(); } catch { }
                    return (false, capturedEarlyStopEx is not null
                        ? LocFmt("radioConnectErrorFmt", station.Name, AppDiagnosticsLogger.SanitizeText(capturedEarlyStopEx.Message))
                        : LocFmt("radioStreamEndedFmt", station.Name));
                }

                StartIcyMetadataLoop(station.Id, resolvedStreamUrl, newIcyCts!);
                NotifyStatus();
                return (true, LocFmt("radioPlayingFmt", station.Name));
            }
            finally
            {
                if (!ownershipTransferred)
                {
                    try { validatedHttpStream?.Dispose(); } catch { }
                    try { streamResponse?.Dispose(); } catch { }
                }
            }
        }
        catch (OperationCanceledException) when (connectToken.IsCancellationRequested)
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
                        _statusMessage = LocFmt("radioSignalLostReconnectFmt", station.Name, nextAttempt);
                    }
                    else
                    {
                        _lastAppliedAutoContextKey = "";
                        _signalState = "error";
                        _statusMessage = LocFmt("radioSignalLostFmt", station.Name);
                    }
                }
            }
            NotifyStatus();
            if (scheduleNextReconnect)
                ScheduleReconnectAttempt(station.Id, station.Name, nextAttempt, reconnectGen);
            return (false, LocFmt("radioConnectErrorFmt", station.Name, AppDiagnosticsLogger.SanitizeText(ex.Message)));
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_connectCts, cts))
                    _connectCts = null;
            }
            cts.Dispose();
        }
    }

    public void Stop() => StopInternal(notify: true, preserveSleepTimer: false);

    public void SetVolumePercent(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        RadioConfigSnapshot cfgSnap;
        lock (ConfigService.StateSyncRoot)
        {
            _configService.Current.RadioVolumePercent = clamped;
            cfgSnap = CaptureRadioConfigSnapshot(_configService.Current);
        }
        lock (_sync)
            ApplyEffectiveVolumeLocked(cfgSnap);
        NotifyStatus();
    }

    public void SetDspMode(string mode)
    {
        string norm = NormalizeDspMode(mode);
        lock (ConfigService.StateSyncRoot)
            _configService.Current.RadioDspMode = norm;
        _configService.Save();
        lock (_sync)
            _dspProvider?.SetDspMode(norm);
        NotifyStatus();
    }

    /// <summary>
    /// Applies the currently saved RadioDspMode to the live audio DSP pipeline without re-saving config.
    /// </summary>
    public void RefreshDspMode()
    {
        string mode;
        lock (ConfigService.StateSyncRoot)
            mode = _configService.Current.RadioDspMode;
        string norm = NormalizeDspMode(mode);
        lock (_sync)
            _dspProvider?.SetDspMode(norm);
        NotifyStatus();
    }

    /// <summary>
    /// Temporarily attenuates radio volume to 25% while COVAS or alert speech is active.
    /// </summary>
    public void SetDucked(bool ducked)
    {
        var cfgSnap = ReadRadioConfigSnapshot();
        bool changed;
        lock (_sync)
        {
            bool prev = IsEffectivelyDuckedLocked(cfgSnap);
            _speechDucked = ducked;
            bool next = IsEffectivelyDuckedLocked(cfgSnap);
            changed = prev != next;
            if (changed)
                ApplyEffectiveVolumeLocked(cfgSnap);
        }
        if (changed)
            NotifyStatus();
    }

    /// <summary>
    /// Temporarily attenuates radio volume during combat/interdiction when enabled.
    /// </summary>
    public void SetCombatDucked(bool combatDucked)
    {
        if (_combatDucked == combatDucked)
            return;
        var cfgSnap = ReadRadioConfigSnapshot();
        bool changed;
        lock (_sync)
        {
            bool prev = IsEffectivelyDuckedLocked(cfgSnap);
            _combatDucked = combatDucked;
            bool next = IsEffectivelyDuckedLocked(cfgSnap);
            changed = prev != next;
            if (changed)
                ApplyEffectiveVolumeLocked(cfgSnap);
        }
        if (changed)
            NotifyStatus();
    }

    /// <summary>
    /// Triggers a brief subspace static interference burst during hyperspace (Witchspace) transitions.
    /// </summary>
    public void TriggerWitchspaceStatic()
    {
        bool enabled;
        lock (ConfigService.StateSyncRoot)
            enabled = _configService.Current.RadioWitchspaceStaticEnabled;
        if (!enabled)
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
        bool wasDisposed;
        lock (_sync)
        {
            wasDisposed = _disposed;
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
        if (wasDisposed)
            return;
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
        return ComputeEffectiveGain(baseGain, isDucked);
    }

    private static float ComputeEffectiveGain(float baseChannelGain, bool isDucked) =>
        isDucked ? baseChannelGain * 0.25f : baseChannelGain;

    /// <summary>
    /// Recomputes live playback gain when Master Volume or Radio Mute changes in the mixer.
    /// </summary>
    public void RefreshMixerGain()
    {
        var cfgSnap = ReadRadioConfigSnapshot();
        lock (_sync)
            ApplyEffectiveVolumeLocked(cfgSnap);
        NotifyStatus();
    }

    /// <summary>
    /// Recomputes ducking gain immediately when Auto-Duck or Combat-Duck settings change.
    /// </summary>
    public void RefreshDuckingState() => RefreshMixerGain();

    private readonly record struct RadioConfigSnapshot(
        int VolumePercent,
        string DspMode,
        bool SquelchEnabled,
        string OutputDeviceId,
        float BaseChannelGain,
        bool AutoDuckEnabled,
        bool CombatDuckEnabled);

    private RadioConfigSnapshot ReadRadioConfigSnapshot()
    {
        lock (ConfigService.StateSyncRoot)
            return CaptureRadioConfigSnapshot(_configService.Current);
    }

    private static RadioConfigSnapshot CaptureRadioConfigSnapshot(AppConfig cfg) => new(
        VolumePercent: Math.Clamp(cfg.RadioVolumePercent, 0, 100),
        DspMode: NormalizeDspMode(cfg.RadioDspMode),
        SquelchEnabled: cfg.RadioSquelchEnabled,
        OutputDeviceId: cfg.AudioRadioOutputDeviceId,
        BaseChannelGain: AudioPlaybackHelper.ComputeChannelGain(cfg, "radio"),
        AutoDuckEnabled: cfg.RadioAutoDuckEnabled,
        CombatDuckEnabled: cfg.RadioCombatDuckEnabled);

    private bool IsEffectivelyDuckedLocked(RadioConfigSnapshot cfgSnap) =>
        (_speechDucked && cfgSnap.AutoDuckEnabled) ||
        (_combatDucked && cfgSnap.CombatDuckEnabled);

    private bool IsEffectivelyDuckedSnapshot(RadioConfigSnapshot cfgSnap)
    {
        lock (_sync) return IsEffectivelyDuckedLocked(cfgSnap);
    }

    private void ApplyEffectiveVolumeLocked(RadioConfigSnapshot cfgSnap)
    {
        float target = ComputeEffectiveGain(cfgSnap.BaseChannelGain, IsEffectivelyDuckedLocked(cfgSnap));
        _dspProvider?.SetTargetGain(target);
    }

    private enum IcyFetchOutcome
    {
        Success,
        Unsupported,
        TransientError
    }

    private static async Task<(HttpResponseMessage? Response, string FinalUrl)> SendWithValidatedRedirectsAsync(
        string startUrl,
        bool requestIcyMeta,
        CancellationToken ct)
    {
        string currentUrl = startUrl;
        for (int hop = 0; hop < 5; hop++)
        {
            if (!IsValidStreamUrl(currentUrl))
                return (null, currentUrl);

            using var req = new HttpRequestMessage(HttpMethod.Get, currentUrl);
            if (requestIcyMeta)
                req.Headers.TryAddWithoutValidation("Icy-MetaData", "1");
            req.Headers.UserAgent.Add(HttpClientHeaderDefaults.UserAgent);

            var resp = await IcyHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && resp.Headers.Location is { } location)
            {
                string? nextUrl = null;
                try
                {
                    var nextUri = location.IsAbsoluteUri
                        ? location
                        : (Uri.TryCreate(new Uri(currentUrl), location, out var resolved) ? resolved : null);
                    nextUrl = nextUri?.AbsoluteUri;
                }
                finally
                {
                    resp.Dispose();
                }

                if (string.IsNullOrEmpty(nextUrl) || !IsValidStreamUrl(nextUrl))
                    return (null, nextUrl ?? currentUrl);
                currentUrl = nextUrl;
                continue;
            }

            return (resp, currentUrl);
        }

        return (null, currentUrl);
    }

    private void StartIcyMetadataLoop(string stationId, string streamUrl, CancellationTokenSource icyCts)
    {
        CancellationToken ct = icyCts.Token;
        _ = Task.Run(async () =>
        {
            try
            {
                while (!ct.IsCancellationRequested && !_disposed)
                {
                    try
                    {
                        var (outcome, title) = await FetchIcyNowPlayingAsync(streamUrl, ct).ConfigureAwait(false);
                        if (outcome == IcyFetchOutcome.Unsupported)
                            return;

                        if (outcome == IcyFetchOutcome.Success && !string.IsNullOrWhiteSpace(title))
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
                        // Non-fatal: transient HTTP or ICY framing timeout
                    }

                    try { await Task.Delay(TimeSpan.FromSeconds(22), ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                }
            }
            finally
            {
                lock (_sync)
                {
                    if (ReferenceEquals(_icyCts, icyCts))
                        _icyCts = null;
                }
                icyCts.Dispose();
            }
        });
    }

    internal static string ParseIcyMetadataTitle(string rawMetadata)
    {
        if (string.IsNullOrWhiteSpace(rawMetadata))
            return "";
        var match = IcyTitleRegex().Match(rawMetadata);
        if (!match.Success)
            return "";
        string title = match.Groups[1].Value.Trim();
        if (title.Length <= 120)
            return title;
        int take = char.IsHighSurrogate(title[119]) ? 119 : 120;
        return title[..take].TrimEnd() + "…";
    }

    private static async Task<(IcyFetchOutcome Outcome, string? Title)> FetchIcyNowPlayingAsync(string streamUrl, CancellationToken ct)
    {
        using var fetchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        fetchCts.CancelAfter(TimeSpan.FromSeconds(10));
        var fetchCt = fetchCts.Token;

        var (resp, _) = await SendWithValidatedRedirectsAsync(streamUrl, requestIcyMeta: true, fetchCt).ConfigureAwait(false);
        using (resp)
        {
            if (resp is null || !resp.IsSuccessStatusCode)
                return (IcyFetchOutcome.TransientError, null);

            if (!resp.Headers.TryGetValues("icy-metaint", out var metaVals) ||
                !int.TryParse(metaVals.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int metaInt) ||
                metaInt <= 0 || metaInt > 262144)
            {
                return (IcyFetchOutcome.Unsupported, null);
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(fetchCt).ConfigureAwait(false);
            byte[] buf = ArrayPool<byte>.Shared.Rent(Math.Max(4080, Math.Min(8192, metaInt)));
            try
            {
                int remaining = metaInt;
                while (remaining > 0)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(0, Math.Min(buf.Length, remaining)), fetchCt).ConfigureAwait(false);
                    if (n <= 0) return (IcyFetchOutcome.TransientError, null);
                    remaining -= n;
                }

                if (await stream.ReadAsync(buf.AsMemory(0, 1), fetchCt).ConfigureAwait(false) != 1)
                    return (IcyFetchOutcome.TransientError, null);

                int metaLen = buf[0] * 16;
                if (metaLen <= 0)
                    return (IcyFetchOutcome.Success, null);

                int readTotal = 0;
                while (readTotal < metaLen)
                {
                    int n = await stream.ReadAsync(buf.AsMemory(readTotal, metaLen - readTotal), fetchCt).ConfigureAwait(false);
                    if (n <= 0) break;
                    readTotal += n;
                }

                string raw = Encoding.UTF8.GetString(buf, 0, readTotal).TrimEnd('\0');
                return (IcyFetchOutcome.Success, ParseIcyMetadataTitle(raw));
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buf);
            }
        }
    }

    private static (WaveStream Reader, RadioDspSampleProvider Dsp, IWavePlayer Output) CreateRadioPipeline(
        string resolvedStreamUrl,
        string dspMode,
        float initialGain,
        bool squelch,
        string outDeviceId,
        Stream? validatedHttpStream = null,
        IDisposable? ownedHttpResource = null)
    {
        WaveStream? reader = null;
        IWavePlayer? wo = null;
        try
        {
            reader = PlatformServices.AudioOutput.CreateRadioStreamReader(resolvedStreamUrl, validatedHttpStream, ownedHttpResource);
            var sp = new RadioDspSampleProvider(reader.ToSampleProvider(), dspMode, initialGain, squelch ? 300 : 0);
            wo = AudioPlaybackHelper.CreateAndInitOutputPlayer(sp, latencyMs: 90, deviceId: outDeviceId);
            return (reader, sp, wo);
        }
        catch
        {
            try { (reader as IAbortableWaveStream)?.Abort(); } catch { }
            try { wo?.Dispose(); } catch { }
            if (reader is not null)
            {
                try { reader.Dispose(); } catch { }
            }
            else
            {
                try { validatedHttpStream?.Dispose(); } catch { }
                try { ownedHttpResource?.Dispose(); } catch { }
            }
            throw;
        }
    }

    private void StopInternal(bool notify, bool preserveSleepTimer, bool preserveAutoContext = false, string nextSignalState = "standby")
    {
        CancellationTokenSource? connectCts;
        CancellationTokenSource? icyCts;
        System.Threading.Timer? sleepTimer = null;
        IWavePlayer? output;
        WaveStream? reader;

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
            if (!preserveAutoContext)
                _lastAppliedAutoContextKey = "";
            _nowPlaying = "";
            _signalState = nextSignalState;
            if (string.Equals(nextSignalState, "standby", StringComparison.Ordinal))
                _statusMessage = Loc("radioStandbyMsg");
        }

        try { connectCts?.Cancel(); } catch { }
        try { icyCts?.Cancel(); } catch { }
        try { sleepTimer?.Dispose(); } catch { }
        // Abort blocking stream decoders (e.g. Linux ffmpeg pipe) before stopping output to prevent join stalls.
        try { (reader as IAbortableWaveStream)?.Abort(); } catch { }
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
        WaveStream? deadReader = null;

        lock (_sync)
        {
            if (!ReferenceEquals(_output, sourceOutput) || !_isPlaying || _disposed)
                return;

            _isPlaying = false;
            deadIcyCts = _icyCts;
            _icyCts = null;
            deadOutput = _output;
            _output = null;
            _dspProvider = null;
            deadReader = _reader;
            _reader = null;

            if (_reconnectAttempts < 3)
            {
                _reconnectAttempts++;
                attempt = _reconnectAttempts;
                shouldReconnect = true;
                reconnectGen = Volatile.Read(ref _sessionGeneration);
                _signalState = "reconnecting";
                _statusMessage = LocFmt("radioSignalLostReconnectFmt", stationName, attempt);
            }
            else
            {
                _lastAppliedAutoContextKey = "";
                _signalState = "error";
                _statusMessage = error is not null ? LocFmt("radioStreamLostFmt", stationName) : LocFmt("radioStreamEndedFmt", stationName);
            }
        }

        if (deadIcyCts is not null)
        {
            try { deadIcyCts.Cancel(); } catch { }
        }

        if (deadOutput is not null || deadReader is not null)
        {
            // Offload disposal off the PlaybackStopped thread to avoid self-joining;
            // abort blocking decoders (e.g. Linux ffmpeg pipe) before disposing output.
            _ = Task.Run(() =>
            {
                if (deadReader is not null)
                    try { (deadReader as IAbortableWaveStream)?.Abort(); } catch { }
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
                    await PlayCoreAsync(stationId, isReconnect: true, expectedGeneration: reconnectGen).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppDiagnosticsLogger.Warn("CockpitRadioService", $"Stream reconnect attempt {attempt} failed ({stationName}): {ex.Message}");
            }
        });
    }

    private void NotifyStatus()
    {
        var handlers = StatusChanged;
        if (handlers is null)
            return;

        var status = GetStatus();
        foreach (var handler in Delegate.EnumerateInvocationList(handlers))
        {
            try
            {
                handler(status);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("CockpitRadioService", $"StatusChanged listener error: {ex.Message}");
            }
        }
    }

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

        private enum RadioDspKind : byte { HiFi, Cockpit, Comms }

        private sealed record RadioFilterSet(RadioDspKind Kind, string Mode, BiQuadFilter[] Hp, BiQuadFilter[] Lp, BiQuadFilter[] Shelf);

        private readonly ISampleProvider _source;
        private readonly int _channels;
        private readonly int _sampleRate;
        private readonly float _maxCutoff;
        private int _bandsSeq;
        private readonly Complex[] _fftBuf = new Complex[FftSize];
        private readonly float[] _scratchBands = new float[BandCount];
        private readonly float[] _smoothedBands = new float[BandCount];
        private readonly float[] _publishedBands = new float[BandCount];
        private readonly int[] _bandStart = new int[BandCount];
        private readonly int[] _bandEnd = new int[BandCount];
        private readonly double[] _bandTiltDb = new double[BandCount];
        private readonly Random _rng = new();

        private volatile RadioFilterSet _filterSet = new(RadioDspKind.HiFi, "hifi", Array.Empty<BiQuadFilter>(), Array.Empty<BiQuadFilter>(), Array.Empty<BiQuadFilter>());
        private float _currentGain;
        private float _targetGain;
        private int _pendingStaticBurstSamples;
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
            _maxCutoff = _sampleRate * 0.45f;
            _currentGain = Math.Clamp(initialGain, 0f, 1f);
            Volatile.Write(ref _targetGain, _currentGain);

            // Cap at ~13.5 kHz because 128 kbps MP3 streams low-pass above ~15 kHz
            int usableMaxBin = Math.Clamp((int)(13500.0 * FftSize / _sampleRate), 32, FftSize / 2);
            const double minFreqBin = 1.0;
            double logRatio = Math.Log(usableMaxBin / minFreqBin);
            for (int b = 0; b < BandCount; b++)
            {
                int bStart = Math.Clamp((int)Math.Round(minFreqBin * Math.Exp(logRatio * b / BandCount)), 1, usableMaxBin - 1);
                int bEnd = Math.Clamp((int)Math.Round(minFreqBin * Math.Exp(logRatio * (b + 1) / BandCount)), bStart + 1, usableMaxBin);
                _bandStart[b] = bStart;
                _bandEnd[b] = bEnd;
                _bandTiltDb[b] = 16.0 * (b / (double)(BandCount - 1));
            }

            SetDspMode(dspMode);
            if (initialSquelchMs > 0)
                TriggerStaticBurst(initialSquelchMs);
        }

        public void SetTargetGain(float gain) =>
            Volatile.Write(ref _targetGain, Math.Clamp(gain, 0f, 1f));

        public void TriggerStaticBurst(int durationMs)
        {
            int samples = (int)(_sampleRate * (Math.Clamp(durationMs, 80, 1200) / 1000.0)) * _channels;
            Interlocked.Exchange(ref _pendingStaticBurstSamples, Math.Max(1, samples));
        }

        public void SetDspMode(string mode)
        {
            string norm = NormalizeDspMode(mode);
            RadioDspKind kind = norm switch
            {
                "comms" => RadioDspKind.Comms,
                "cockpit" => RadioDspKind.Cockpit,
                _ => RadioDspKind.HiFi
            };
            if (kind == RadioDspKind.HiFi)
            {
                _filterSet = new RadioFilterSet(kind, norm, Array.Empty<BiQuadFilter>(), Array.Empty<BiQuadFilter>(), Array.Empty<BiQuadFilter>());
                return;
            }

            var hp = new BiQuadFilter[_channels];
            var lp = new BiQuadFilter[_channels];
            var shelf = new BiQuadFilter[_channels];
            for (int c = 0; c < _channels; c++)
                CreateChannelFilters(norm, c, hp, lp, shelf);
            _filterSet = new RadioFilterSet(kind, norm, hp, lp, shelf);
        }

        private void CreateChannelFilters(string normMode, int ch, BiQuadFilter[] hp, BiQuadFilter[] lp, BiQuadFilter[] shelf)
        {
            if (normMode == "comms")
            {
                hp[ch] = BiQuadFilter.HighPassFilter(_sampleRate, MathF.Min(360f, _maxCutoff * 0.5f), 0.8f);
                lp[ch] = BiQuadFilter.LowPassFilter(_sampleRate, MathF.Min(3100f, _maxCutoff), 0.8f);
                shelf[ch] = BiQuadFilter.PeakingEQ(_sampleRate, MathF.Min(1400f, _maxCutoff), 1.2f, 3.5f);
            }
            else if (normMode == "cockpit")
            {
                hp[ch] = BiQuadFilter.HighPassFilter(_sampleRate, MathF.Min(55f, _maxCutoff * 0.5f), 0.7f);
                lp[ch] = BiQuadFilter.LowPassFilter(_sampleRate, MathF.Min(14500f, _maxCutoff), 0.7f);
                shelf[ch] = BiQuadFilter.LowShelf(_sampleRate, MathF.Min(160f, _maxCutoff * 0.5f), 0.8f, 3.0f);
            }
        }

        public float[] GetSpectrumSnapshot()
        {
            var snap = new float[BandCount];
            CopySpectrumSnapshot(snap);
            return snap;
        }

        public int CopySpectrumSnapshot(Span<float> destination)
        {
            int count = Math.Min(BandCount, destination.Length);
            if (count <= 0)
                return 0;

            for (int attempt = 0; attempt < 16; attempt++)
            {
                int seq1 = Volatile.Read(ref _bandsSeq);
                if ((seq1 & 1) != 0)
                {
                    Thread.SpinWait(1);
                    continue;
                }
                _publishedBands.AsSpan(0, count).CopyTo(destination);
                Thread.MemoryBarrier();
                if (Volatile.Read(ref _bandsSeq) == seq1)
                    return count;
            }

            destination[..count].Clear();
            return count;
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
            var filters = _filterSet;
            int channels = _channels;
            var modeKind = filters.Kind;
            var hp = filters.Hp;
            var lp = filters.Lp;
            var shelf = filters.Shelf;
            bool applyDsp = modeKind != RadioDspKind.HiFi && hp.Length >= channels;
            bool isComms = modeKind == RadioDspKind.Comms;
            float[] hann = AudioPlaybackHelper.HannWindow512;
            float targetGain = Volatile.Read(ref _targetGain);
            int requestedBurst = Interlocked.Exchange(ref _pendingStaticBurstSamples, 0);
            if (requestedBurst > 0)
            {
                _staticSamplesRemaining = requestedBurst;
                _staticTotalSamples = requestedBurst;
            }

            // ~250ms smooth ramp per sample
            float gainStep = 1.0f / Math.Max(1f, _sampleRate * 0.25f * channels);
            double staticPhaseInc = 2.0 * Math.PI * 1050.0 / (_sampleRate * channels);
            float invStaticTotal = _staticTotalSamples > 0 ? 1f / _staticTotalSamples : 0f;
            int ch = 0;

            for (int i = 0; i < span.Length; i++)
            {
                float sample = span[i];
                sample = float.IsFinite(sample) ? Math.Clamp(sample, -16f, 16f) : 0f;

                // 1. Apply cabin/comms BiQuadFilter DSP
                if (applyDsp)
                {
                    if (MathF.Abs(sample) < 1e-20f)
                        sample = 0f;
                    sample = hp[ch].Transform(sample);
                    sample = lp[ch].Transform(sample);
                    sample = shelf[ch].Transform(sample);
                    if (!float.IsFinite(sample))
                    {
                        sample = 0f;
                        CreateChannelFilters(filters.Mode, ch, hp, lp, shelf);
                    }
                    else
                    {
                        if (MathF.Abs(sample) < 1e-20f)
                            sample = 0f;
                        if (isComms)
                            sample = MathF.Tanh(sample * 1.35f) * 0.85f;
                    }
                }

                // 2. Mix synthesized squelch / Witchspace static burst if active
                if (_staticSamplesRemaining > 0)
                {
                    float env = _staticSamplesRemaining * invStaticTotal;
                    float noise = ((float)_rng.NextDouble() * 2f - 1f) * 0.28f;
                    _phase += staticPhaseInc;
                    if (_phase >= 2.0 * Math.PI)
                        _phase -= 2.0 * Math.PI;
                    float carrier = (float)Math.Sin(_phase) * 0.04f;
                    sample = sample * (1f - env * 0.75f) + (noise + carrier) * env;
                    _staticSamplesRemaining--;
                }

                if (!float.IsFinite(sample))
                    sample = 0f;

                // 3. Capture pre-fader sample for FFT so visualizer stays lively at any volume
                float fftSample = sample;

                // 4. Smooth gain ramp (volume + COVAS/combat ducking)
                if (_currentGain < targetGain)
                    _currentGain = Math.Min(targetGain, _currentGain + gainStep);
                else if (_currentGain > targetGain)
                    _currentGain = Math.Max(targetGain, _currentGain - gainStep);

                sample *= _currentGain;
                span[i] = sample;

                // 5. Feed mono pre-fader channel into 512-point Hann-windowed FFT
                if (ch == 0)
                {
                    _fftBuf[_fftPos].X = fftSample * hann[_fftPos];
                    _fftBuf[_fftPos].Y = 0;
                    _fftPos++;
                    if (_fftPos >= FftSize)
                    {
                        _fftPos = 0;
                        ComputeBandsIntoScratchAndPublish();
                    }
                }

                if (++ch == channels)
                    ch = 0;
            }
        }

        private void ComputeBandsIntoScratchAndPublish()
        {
            FastFourierTransform.FFT(true, FftM, _fftBuf);

            for (int b = 0; b < BandCount; b++)
            {
                int bStart = _bandStart[b];
                int bEnd = _bandEnd[b];

                double sumSq = 0.0;
                for (int k = bStart; k < bEnd; k++)
                {
                    float re = _fftBuf[k].X;
                    float im = _fftBuf[k].Y;
                    sumSq += re * re + im * im;
                }
                int count = bEnd - bStart;
                double rms = count > 0 ? Math.Sqrt(sumSq / count) : 0.0;

                // Convert to dB and apply +0..+16 dB treble tilt to compensate pink-noise 1/f music roll-off
                double adjustedDb = 20.0 * Math.Log10(rms + 1e-6) + _bandTiltDb[b];

                // Map [-54 dB .. -12 dB] -> [0.0 .. 1.0]
                _scratchBands[b] = double.IsFinite(adjustedDb) ? (float)Math.Clamp((adjustedDb + 54.0) / 42.0, 0.0, 1.0) : 0f;
            }

            for (int b = 0; b < BandCount; b++)
            {
                float norm = _scratchBands[b];
                // Snappy attack, smooth gravity decay
                _smoothedBands[b] = norm > _smoothedBands[b]
                    ? _smoothedBands[b] * 0.30f + norm * 0.70f
                    : _smoothedBands[b] * 0.76f + norm * 0.24f;
            }

            int seq = _bandsSeq;
            Volatile.Write(ref _bandsSeq, seq + 1);
            Thread.MemoryBarrier();
            _smoothedBands.AsSpan().CopyTo(_publishedBands);
            Volatile.Write(ref _bandsSeq, seq + 2);
        }
    }
}
