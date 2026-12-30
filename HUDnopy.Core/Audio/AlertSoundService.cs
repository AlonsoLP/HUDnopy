// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Audio/AlertSoundService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Audio playback manager for built-in and user-supplied alert sound files.
// -----------------------------------------------------------------------------

using System.IO;
using System.Text.Json;
using HUDnopy.Models;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using HUDnopy.Localization;

namespace HUDnopy.Services;

/// <summary>
/// Audio playback manager for built-in and user-supplied alert sound files.
/// </summary>
public sealed record AlertSoundProfileOption(string Id, string Name)
{
    public override string ToString() => Name;
}

public sealed class AlertSoundService : IDisposable
{
    private const int MinimumSampleRate = 8000;
    private const int MaximumSampleRate = 48000;
    private const int MaximumNotesPerProfile = 32;
    private const int MaximumNoteDurationMilliseconds = 3000;
    private const double MinInstrumentFreqHz = 55.0;
    private const double MaxInstrumentFreqHz = 4000.0;
    private const int MinInstrumentDurationMs = 20;
    private const int MaxInstrumentDurationMs = 450;
    public const string FileProfilePrefix = "file:";
    private static readonly StringComparer PathKeyComparer =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly System.Collections.Frozen.FrozenSet<string> SupportedExtensions =
        System.Collections.Frozen.FrozenSet.ToFrozenSet([".wav", ".mp3", ".aif", ".aiff", ".m4a", ".aac", ".wma", ".flac"], StringComparer.OrdinalIgnoreCase);
    private static readonly System.Collections.Frozen.FrozenSet<string> CrossPlatformManagedExtensions =
        System.Collections.Frozen.FrozenSet.ToFrozenSet([".wav", ".aif", ".aiff"], StringComparer.OrdinalIgnoreCase);
    private readonly string _baseDirectory = AppContext.BaseDirectory;
    private readonly AlertService _alertService;
    private readonly ConfigService _configService;
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    private readonly SoundLibrary _library;
    private readonly Dictionary<string, SoundProfile> _profiles;
    private readonly Lock _playbacksLock = new();
    private readonly HashSet<Action> _activeDisposers = new();
    private int _activePlaybackCount;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte[]> _synthesizedWaveCache =
        new(StringComparer.OrdinalIgnoreCase);
    private volatile SoundCatalog _soundCatalog = new([], new Dictionary<string, string>(PathKeyComparer), []);

    public IReadOnlyList<AlertSoundProfileOption> Profiles => _soundCatalog.Options;
    public IReadOnlyList<string> DirectoryErrors => _soundCatalog.Errors;
    public int MigratedProfileCount { get; private set; }
    public string? MigrationError { get; private set; }
    public event Action<string>? PlaybackFailed;

    public AlertSoundService(AlertService alertService, ConfigService configService)
    {
        _alertService = alertService;
        _configService = configService;
        string initLanguage;
        lock (ConfigService.StateSyncRoot)
            initLanguage = configService.Current.InterfaceLanguage;
        var errors = SoundProfileTranslations.Errors(initLanguage);
        string libraryPath = Path.Combine(_baseDirectory, "Audio", "alert-sound-library.json");
        if (!File.Exists(libraryPath))
            throw new FileNotFoundException(errors["libraryMissing"], libraryPath);

        try
        {
            using var stream = File.OpenRead(libraryPath);
            _library = JsonSerializer.Deserialize(stream, CoreJsonContext.Default.SoundLibrary)
                ?? throw new InvalidDataException(errors["libraryEmpty"]);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException(string.Format(errors["libraryMalformed"], ex.Message), ex);
        }

        ValidateLibrary(_library, libraryPath, errors);
        _profiles = _library.Profiles.ToDictionary(profile => profile.Id, StringComparer.OrdinalIgnoreCase);
        ReloadProfiles();

        string[] retiredAutomaticProfiles = { "AutoCombat", "AutoTransport", "AutoExploration" };
        lock (ConfigService.StateSyncRoot)
        {
            foreach (var preference in configService.Current.AlertPreferences.Values)
            {
                if (string.IsNullOrWhiteSpace(preference.SoundProfile) ||
                    retiredAutomaticProfiles.Contains(preference.SoundProfile, StringComparer.OrdinalIgnoreCase) ||
                    (!_profiles.ContainsKey(preference.SoundProfile) &&
                     !preference.SoundProfile.StartsWith(FileProfilePrefix, StringComparison.OrdinalIgnoreCase)))
                {
                    preference.SoundProfile = "Auto";
                    MigratedProfileCount++;
                }
            }
        }

        if (MigratedProfileCount > 0)
        {
            try
            {
                configService.SaveChecked();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or System.Security.Cryptography.CryptographicException)
            {
                MigrationError = ex.Message;
            }
        }

        alertService.AlertTriggered += OnAlertTriggered;
    }

    public void ReloadProfiles()
    {
        var files = new Dictionary<string, string>(PathKeyComparer);
        var errors = new List<string>();
        string[] directories;
        lock (ConfigService.StateSyncRoot)
        {
            directories = _configService.Current.AlertSoundDirectories?.ToArray() ?? Array.Empty<string>();
        }
        var allowedExtensions = OperatingSystem.IsWindows() ? SupportedExtensions : CrossPlatformManagedExtensions;
        foreach (string directory in directories)
        {
            try
            {
                if (JournalEventHelpers.HasReparsePointInPath(directory))
                    continue;
                foreach (FileInfo info in new DirectoryInfo(directory).EnumerateFiles())
                {
                    if (!allowedExtensions.Contains(info.Extension))
                        continue;
                    if (JournalEventHelpers.IsFileInfoReparsePoint(info))
                        continue;
                    string fullPath = info.FullName;
                    files.TryAdd(FileProfilePrefix + fullPath, fullPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                errors.Add($"{directory}: {ex.Message}");
            }
        }
        string language;
        lock (ConfigService.StateSyncRoot)
            language = _configService.Current.InterfaceLanguage;
        var options = BuildLocalizedProfileOptions(language, files);
        _soundCatalog = new SoundCatalog(options, files, errors);
    }

    /// <summary>
    /// Returns built-in and custom alert sound profiles formatted and sorted for the requested UI language.
    /// </summary>
    public IReadOnlyList<AlertSoundProfileOption> GetProfilesForLanguage(string? language) =>
        BuildLocalizedProfileOptions(language, _soundCatalog.Files);

    private AlertSoundProfileOption[] BuildLocalizedProfileOptions(string? language, IReadOnlyDictionary<string, string> files)
    {
        string resolved = LanguageCatalog.ResolveOrDefault(language);
        var comparer = StringComparer.Create(LanguageCatalog.GetCulture(resolved), ignoreCase: true);
        return _library.Profiles
            .Select(profile => new AlertSoundProfileOption(
                profile.Id,
                SoundProfileTranslations.Name(profile.Id, profile.Name, resolved)))
            .OrderBy(option => string.Equals(option.Id, "Auto", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(option => option.Name, comparer)
            .Concat(files
                .Select(pair => new AlertSoundProfileOption(pair.Key, $"{Path.GetFileName(pair.Value)} — {Path.GetDirectoryName(pair.Value)}"))
                .OrderBy(option => option.Name, comparer))
            .ToArray();
    }

    public void PlayPreview(string alertId, string profileId) =>
        Play(alertId, AlertSeverity.Information, profileId);

    /// <summary>
    /// Plays a subtle synthesized aviation instrument cue tone through the alerts channel without blocking the caller.
    /// </summary>
    public void PlayInstrumentTone(double frequencyHz, int durationMs, double gainScale = 0.25)
    {
        if (IsDisposed || !AudioPlaybackHelper.IsLocalOutputSupported)
            return;

        double safeFreq = double.IsFinite(frequencyHz) ? Math.Clamp(frequencyHz, MinInstrumentFreqHz, MaxInstrumentFreqHz) : 880.0;
        int safeDuration = Math.Clamp(durationMs, MinInstrumentDurationMs, MaxInstrumentDurationMs);
        double safeScale = double.IsFinite(gainScale) ? Math.Clamp(gainScale, 0.05, 0.8) : 0.25;
        double volume;
        lock (ConfigService.StateSyncRoot)
            volume = AudioPlaybackHelper.ComputeChannelGain(_configService.Current, "alerts") * safeScale;
        if (volume <= 0.001)
            return;

        double quantizedFreq = Math.Round(safeFreq / 5.0) * 5.0;
        string key = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"tone:{quantizedFreq:0}:{safeDuration}");
        StartBackgroundPlayback($"Instrument {Math.Round(safeFreq):0}Hz", volume, () =>
        {
            if (!_synthesizedWaveCache.TryGetValue(key, out byte[]? wav))
            {
                wav = SynthesizeInstrumentSequenceBytes([(quantizedFreq, safeDuration)], gapMs: 0);
                if (_synthesizedWaveCache.Count < 128)
                    _synthesizedWaveCache.TryAdd(key, wav);
            }
            var ms = new MemoryStream(wav, writable: false);
            return (ms, new WaveFileReader(ms));
        });
    }

    /// <summary>
    /// Plays a multi-note sequential aviation instrument chime through a single alerts player and concurrency slot.
    /// </summary>
    public void PlayInstrumentSequence(
        string cueId,
        ReadOnlySpan<(double FreqHz, int DurationMs)> notes,
        int gapMs = 20,
        double gainScale = 0.25)
    {
        if (IsDisposed || notes.Length == 0 || !AudioPlaybackHelper.IsLocalOutputSupported)
            return;

        double safeScale = double.IsFinite(gainScale) ? Math.Clamp(gainScale, 0.05, 0.8) : 0.25;
        double volume;
        lock (ConfigService.StateSyncRoot)
            volume = AudioPlaybackHelper.ComputeChannelGain(_configService.Current, "alerts") * safeScale;
        if (volume <= 0.001)
            return;

        int safeGap = Math.Clamp(gapMs, 0, 150);
        var noteHash = new HashCode();
        for (int i = 0; i < notes.Length; i++)
        {
            double f = double.IsFinite(notes[i].FreqHz) ? Math.Clamp(notes[i].FreqHz, MinInstrumentFreqHz, MaxInstrumentFreqHz) : 880.0;
            int d = Math.Clamp(notes[i].DurationMs, MinInstrumentDurationMs, MaxInstrumentDurationMs);
            noteHash.Add(f);
            noteHash.Add(d);
        }
        string key = $"seq:{cueId}:{safeGap}:{noteHash.ToHashCode()}";
        byte[]? cached = _synthesizedWaveCache.GetValueOrDefault(key);
        (double FreqHz, int DurationMs)[]? notesCopy = cached is null ? notes.ToArray() : null;

        StartBackgroundPlayback($"Instrument {cueId}", volume, () =>
        {
            if (!_synthesizedWaveCache.TryGetValue(key, out byte[]? wav))
            {
                wav = cached ?? SynthesizeInstrumentSequenceBytes(notesCopy!, safeGap);
                if (_synthesizedWaveCache.Count < 128)
                    _synthesizedWaveCache.TryAdd(key, wav);
            }
            var ms = new MemoryStream(wav, writable: false);
            return (ms, new WaveFileReader(ms));
        });
    }

    private void OnAlertTriggered(AlertNotification alert, AlertChannelPreferences preferences)
    {
        if (preferences.SoundEnabled)
            Play(alert.AlertId, alert.Severity, preferences.SoundProfile);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _alertService.AlertTriggered -= OnAlertTriggered;

        Action[] disposers;
        lock (_playbacksLock)
        {
            disposers = _activeDisposers.ToArray();
            _activeDisposers.Clear();
        }
        foreach (var disposeAction in disposers)
            disposeAction();
    }

    internal static WaveStream OpenCustomAlertReader(string path, bool isWindows)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (JournalEventHelpers.HasReparsePointInPath(path))
            throw new IOException($"Refusing to open symbolic link audio file '{path}'.");
        if (isWindows)
            return new AudioFileReader(path);

        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".wav" => new WaveFileReader(path),
            ".aif" or ".aiff" => new AiffFileReader(path),
            _ => throw new NotSupportedException(
                $"Custom alert audio format '{ext}' is only supported on Windows; use .wav or .aiff on Linux.")
        };
    }

    private void Play(string alertId, AlertSeverity severity, string? selectedProfile)
    {
        if (IsDisposed || !AudioPlaybackHelper.IsLocalOutputSupported)
            return;
        double volume;
        lock (ConfigService.StateSyncRoot)
            volume = AudioPlaybackHelper.ComputeChannelGain(_configService.Current, "alerts");
        if (volume <= 0.001)
            return;

        string profileName = selectedProfile ?? "Auto";
        StartBackgroundPlayback(profileName, volume, () =>
        {
            if (selectedProfile?.StartsWith(FileProfilePrefix, StringComparison.OrdinalIgnoreCase) == true)
            {
                if (!_soundCatalog.Files.TryGetValue(selectedProfile, out string? path))
                {
                    string lang;
                    lock (ConfigService.StateSyncRoot)
                        lang = _configService.Current.InterfaceLanguage;
                    throw new FileNotFoundException(
                        string.Format(SettingsTranslations.ForLanguage(lang)["soundMissing"],
                            selectedProfile[FileProfilePrefix.Length..]));
                }
                return (null, OpenCustomAlertReader(path, OperatingSystem.IsWindows()));
            }

            SoundProfile profile = ResolveProfile(alertId, severity, selectedProfile);
            var ms = CreateWaveStream(profile);
            return (ms, new WaveFileReader(ms));
        });
    }

    private void StartBackgroundPlayback(
        string displayName,
        double volume,
        Func<(Stream? Stream, WaveStream Reader)> readerFactory)
    {
        if (!AudioPlaybackHelper.IsLocalOutputSupported)
            return;

        while (true)
        {
            int cur = Volatile.Read(ref _activePlaybackCount);
            if (cur >= 4)
                return;
            if (Interlocked.CompareExchange(ref _activePlaybackCount, cur + 1, cur) == cur)
                break;
        }

        _ = Task.Run(() =>
        {
            Lock playbackLock = new();
            Stream? stream = null;
            WaveStream? reader = null;
            IWavePlayer? output = null;
            bool playbackDisposed = false;

            Action? disposeSelf = null;
            void DisposePlayback()
            {
                bool shouldDecrement = false;
                Stream? streamToDispose = null;
                WaveStream? readerToDispose = null;
                IWavePlayer? outputToDispose = null;
                try
                {
                    lock (playbackLock)
                    {
                        if (playbackDisposed)
                            return;
                        playbackDisposed = true;
                        shouldDecrement = true;
                        streamToDispose = stream;
                        readerToDispose = reader;
                        outputToDispose = output;
                        stream = null;
                        reader = null;
                        output = null;
                    }

                    if (disposeSelf is not null)
                    {
                        lock (_playbacksLock)
                            _activeDisposers.Remove(disposeSelf);
                    }
                }
                catch (Exception ex) when (!AppDiagnosticsLogger.IsCorruptedStateException(ex))
                {
                    AppDiagnosticsLogger.Warn("AlertSound", $"Playback cleanup failed: {ex.Message}");
                }
                finally
                {
                    if (shouldDecrement)
                        Interlocked.Decrement(ref _activePlaybackCount);
                    try { outputToDispose?.Stop(); } catch { }
                    try { outputToDispose?.Dispose(); } catch { }
                    try { readerToDispose?.Dispose(); } catch { }
                    try { streamToDispose?.Dispose(); } catch { }
                }
            }
            disposeSelf = DisposePlayback;

            try
            {
                bool alreadyDisposed = false;
                lock (_playbacksLock)
                {
                    if (IsDisposed)
                        alreadyDisposed = true;
                    else
                        _activeDisposers.Add(disposeSelf);
                }
                if (alreadyDisposed)
                {
                    DisposePlayback();
                    return;
                }

                var (localStream, localReader) = readerFactory();
                bool abortAfterReader = false;
                lock (playbackLock)
                {
                    if (playbackDisposed || IsDisposed)
                    {
                        abortAfterReader = true;
                    }
                    else
                    {
                        stream = localStream;
                        reader = localReader;
                    }
                }
                if (abortAfterReader)
                {
                    try { localReader.Dispose(); } catch { }
                    try { localStream?.Dispose(); } catch { }
                    DisposePlayback();
                    return;
                }

                var source = new VolumeSampleProvider(localReader.ToSampleProvider()) { Volume = (float)volume };
                string deviceId;
                lock (ConfigService.StateSyncRoot)
                    deviceId = _configService.Current.AudioAlertsOutputDeviceId;
                IWavePlayer localOutput = AudioPlaybackHelper.CreateAndInitOutputPlayer(source, latencyMs: 80, deviceId: deviceId);
                bool abortAfterOutput = false;
                lock (playbackLock)
                {
                    if (playbackDisposed || IsDisposed)
                    {
                        abortAfterOutput = true;
                    }
                    else
                    {
                        output = localOutput;
                    }
                }
                if (abortAfterOutput)
                {
                    try { localOutput.Dispose(); } catch { }
                    DisposePlayback();
                    return;
                }

                localOutput.PlaybackStopped += (_, eventArgs) =>
                {
                    try
                    {
                        if (eventArgs.Exception is not null && !IsDisposed)
                        {
                            string language;
                            lock (ConfigService.StateSyncRoot)
                                language = _configService.Current.InterfaceLanguage;
                            string msg = string.Format(SettingsTranslations.ForLanguage(language)["playbackStopped"],
                                displayName, eventArgs.Exception.Message);
                            AppDiagnosticsLogger.Warn("AlertSound", msg);
                            RaisePlaybackFailed(msg);
                        }
                    }
                    finally
                    {
                        _ = Task.Run(DisposePlayback);
                    }
                };

                lock (playbackLock)
                {
                    if (playbackDisposed || IsDisposed)
                        abortAfterOutput = true;
                    else
                        localOutput.Play();
                }
                if (abortAfterOutput)
                    DisposePlayback();
            }
            catch (Exception exception)
            {
                DisposePlayback();
                if (!IsDisposed)
                {
                    string language;
                    lock (ConfigService.StateSyncRoot)
                        language = _configService.Current.InterfaceLanguage;
                    string msg = string.Format(SettingsTranslations.ForLanguage(language)["playbackError"],
                        displayName, exception.Message);
                    AppDiagnosticsLogger.Warn("AlertSound", msg);
                    RaisePlaybackFailed(msg);
                }
            }
        });
    }

    private void RaisePlaybackFailed(string message)
    {
        var handler = PlaybackFailed;
        if (handler is null)
            return;
        foreach (Action<string> subscriber in Delegate.EnumerateInvocationList(handler))
        {
            try { subscriber(message); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("AlertSound", $"PlaybackFailed subscriber failed: {ex.Message}"); }
        }
    }

    internal static byte[] SynthesizeInstrumentSequenceBytes(ReadOnlySpan<(double FreqHz, int DurationMs)> notes, int gapMs)
    {
        const int sampleRate = 22050;
        int gapSamples = sampleRate * gapMs / 1000;
        int totalSamples = 0;
        for (int n = 0; n < notes.Length; n++)
        {
            int durMs = Math.Clamp(notes[n].DurationMs, MinInstrumentDurationMs, MaxInstrumentDurationMs);
            totalSamples += Math.Max(1, sampleRate * durMs / 1000);
            if (n < notes.Length - 1)
                totalSamples += gapSamples;
        }

        int dataSize = checked(totalSamples * sizeof(short));
        byte[] buffer = new byte[44 + dataSize];
        using var ms = new MemoryStream(buffer, writable: true);
        using var writer = new BinaryWriter(ms, System.Text.Encoding.UTF8, leaveOpen: true);
        AudioPlaybackHelper.WritePcm16WavHeader(writer, sampleRate, dataSize);

        for (int n = 0; n < notes.Length; n++)
        {
            double freq = double.IsFinite(notes[n].FreqHz) ? Math.Clamp(notes[n].FreqHz, MinInstrumentFreqHz, MaxInstrumentFreqHz) : 880.0;
            int durMs = Math.Clamp(notes[n].DurationMs, MinInstrumentDurationMs, MaxInstrumentDurationMs);
            int noteSamples = Math.Max(1, sampleRate * durMs / 1000);
            int fadeSamples = Math.Min(noteSamples / 4, Math.Max(1, sampleRate * 10 / 1000));

            for (int i = 0; i < noteSamples; i++)
            {
                double env = 1.0;
                if (i < fadeSamples)
                    env = (double)i / fadeSamples;
                else if (i > noteSamples - fadeSamples)
                    env = (double)(noteSamples - i) / fadeSamples;

                double phase = 2.0 * Math.PI * freq * i / sampleRate;
                double sampleVal = (Math.Sin(phase) * 0.85 + Math.Sin(phase * 2.0) * 0.15) * env;
                short pcm = (short)Math.Clamp((int)Math.Round(sampleVal * short.MaxValue * 0.6), short.MinValue, short.MaxValue);
                writer.Write(pcm);
            }

            if (n < notes.Length - 1)
            {
                for (int g = 0; g < gapSamples; g++)
                    writer.Write((short)0);
            }
        }

        return buffer;
    }

    private SoundProfile ResolveProfile(string alertId, AlertSeverity severity, string? selectedProfileId)
    {
        string profileId = _profiles.ContainsKey(selectedProfileId ?? "")
            ? selectedProfileId!
            : "Auto";
        var profile = _profiles[profileId];

        if (profile.AutomaticRules is null && profile.SeverityDefaults is null)
            return profile;

        string? resolvedProfileId = null;
        if (profile.AutomaticRules is not null)
            profile.AutomaticRules.TryGetValue(alertId, out resolvedProfileId);
        if (resolvedProfileId is null &&
            profile.SeverityDefaults is not null &&
            profile.SeverityDefaults.TryGetValue(severity.ToString(), out var severityDefault))
            resolvedProfileId = severityDefault;

        if (resolvedProfileId is not null)
            return _profiles[resolvedProfileId];

        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        throw new InvalidDataException(string.Format(SoundProfileTranslations.Errors(lang)["automaticUnresolved"], profile.Id, alertId, severity));
    }

    private MemoryStream CreateWaveStream(SoundProfile profile)
    {
        byte[] cachedBytes = _synthesizedWaveCache.GetOrAdd(
            profile.Id,
            _ => SynthesizeWaveBytes(profile));
        return new MemoryStream(cachedBytes, writable: false);
    }

    private byte[] SynthesizeWaveBytes(SoundProfile profile)
    {
        int gapSamples = _library.GapMilliseconds * _library.SampleRate / 1000;
        int sampleCount = profile.Notes.Sum(note =>
            _library.SampleRate * note.DurationMilliseconds / 1000 + gapSamples);
        int dataSize = checked(sampleCount * sizeof(short));
        var buffer = new byte[44 + dataSize];
        using var audio = new MemoryStream(buffer, writable: true);

        using (var writer = new BinaryWriter(audio, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            AudioPlaybackHelper.WritePcm16WavHeader(writer, _library.SampleRate, dataSize);

            foreach (var note in profile.Notes)
            {
                int toneSamples = _library.SampleRate * note.DurationMilliseconds / 1000;
                for (int sample = 0; sample < toneSamples; sample++)
                {
                    double progress = (double)sample / toneSamples;
                    double envelope = Math.Min(1, Math.Min(progress * 12, (1 - progress) * 5));
                    double phase = 2 * Math.PI * note.Frequency * sample / _library.SampleRate;
                    double fundamental = profile.Waveform switch
                    {
                        "Saturated" => Math.Tanh(Math.Sin(phase) * 2.4),
                        "Square" => Math.Sign(Math.Sin(phase)),
                        "Triangle" => 2 / Math.PI * Math.Asin(Math.Sin(phase)),
                        "Sawtooth" => 2 * (phase / (2 * Math.PI) -
                            Math.Floor(0.5 + phase / (2 * Math.PI))),
                        _ => Math.Sin(phase)
                    };
                    double harmonic = Math.Sin(phase * 2) * profile.HarmonicRatio;
                    double modulation = profile.ModulationFrequency > 0
                        ? 1 - profile.ModulationDepth / 2 +
                          profile.ModulationDepth / 2 *
                          Math.Sin(2 * Math.PI * profile.ModulationFrequency * sample / _library.SampleRate)
                        : 1;
                    double normalized = Math.Clamp(
                        (fundamental + harmonic) * modulation * envelope * profile.Amplitude,
                        -1,
                        1);
                    writer.Write((short)(normalized * short.MaxValue));
                }

                for (int sample = 0; sample < gapSamples; sample++)
                    writer.Write((short)0);
            }
        }

        return buffer;
    }

    private static void ValidateLibrary(SoundLibrary library, string sourcePath, IReadOnlyDictionary<string, string> errors)
    {
        if (library.Profiles is null ||
            library.SampleRate is < MinimumSampleRate or > MaximumSampleRate ||
            library.GapMilliseconds is < 0 or > 500 ||
            library.Profiles.Count == 0)
            throw new InvalidDataException(string.Format(errors["libraryInvalid"], sourcePath));

        var profiles = new Dictionary<string, SoundProfile>(StringComparer.OrdinalIgnoreCase);
        foreach (var profile in library.Profiles)
        {
            if (profile is null ||
                string.IsNullOrWhiteSpace(profile.Id) ||
                string.IsNullOrWhiteSpace(profile.Name) ||
                !profiles.TryAdd(profile.Id, profile))
                throw new InvalidDataException(string.Format(errors["profileDuplicate"], sourcePath));

            bool isAutomatic = profile.AutomaticRules is not null || profile.SeverityDefaults is not null;
            if (isAutomatic)
            {
                if (profile.Notes is null ||
                    profile.Notes.Count > 0 ||
                    profile.AutomaticRules is null ||
                    profile.SeverityDefaults is null ||
                    profile.AutomaticRules.Any(rule =>
                        !AlertDefinitions.All.Any(definition => definition.Id == rule.Key) ||
                        string.IsNullOrWhiteSpace(rule.Value)) ||
                    profile.SeverityDefaults.Any(rule =>
                        !Enum.GetNames<AlertSeverity>().Contains(rule.Key) ||
                        string.IsNullOrWhiteSpace(rule.Value)))
                    throw new InvalidDataException(string.Format(errors["automaticInvalid"], profile.Id));
            }
            else if (profile.Notes is null ||
                     profile.Notes.Count is < 1 or > MaximumNotesPerProfile ||
                     profile.Notes.Any(note => note is null) ||
                     profile.Notes.Any(note =>
                         !double.IsFinite(note.Frequency) ||
                         note.Frequency <= 0 ||
                         note.Frequency >= library.SampleRate / 2 ||
                         note.DurationMilliseconds is < 20 or > MaximumNoteDurationMilliseconds) ||
                     !double.IsFinite(profile.Amplitude) ||
                     profile.Amplitude is <= 0 or > 1 ||
                     !double.IsFinite(profile.HarmonicRatio) ||
                     profile.HarmonicRatio is < -1 or > 1 ||
                     !double.IsFinite(profile.ModulationFrequency) ||
                     profile.ModulationFrequency is < 0 or > 20 ||
                     !double.IsFinite(profile.ModulationDepth) ||
                     profile.ModulationDepth is < 0 or > 1 ||
                     profile.Waveform is not ("Sine" or "Saturated" or "Square" or "Triangle" or "Sawtooth"))
            {
                throw new InvalidDataException(string.Format(errors["recipeInvalid"], profile.Id));
            }
        }

        if (!profiles.ContainsKey("Auto"))
            throw new InvalidDataException(string.Format(errors["automaticMissing"], sourcePath));

        foreach (var profile in library.Profiles.Where(profile =>
                     profile.AutomaticRules is not null || profile.SeverityDefaults is not null))
        {
            IEnumerable<string> targets = profile.AutomaticRules!.Values
                .Concat(profile.SeverityDefaults!.Values);
            foreach (string targetId in targets)
            {
                if (string.IsNullOrWhiteSpace(targetId) ||
                    !profiles.TryGetValue(targetId, out var target) ||
                    target.AutomaticRules is not null ||
                    target.SeverityDefaults is not null)
                    throw new InvalidDataException(string.Format(errors["automaticTarget"], profile.Id, targetId));
            }

            if (!Enum.GetNames<AlertSeverity>().All(name => profile.SeverityDefaults.ContainsKey(name)))
                throw new InvalidDataException(string.Format(errors["automaticSeverity"], profile.Id));
        }
    }

    private sealed record SoundCatalog(
        IReadOnlyList<AlertSoundProfileOption> Options,
        IReadOnlyDictionary<string, string> Files,
        IReadOnlyList<string> Errors);

    internal sealed class SoundLibrary
    {
        public int SampleRate { get; set; }
        public int GapMilliseconds { get; set; }
        public List<SoundProfile> Profiles { get; set; } = new();
    }

    internal sealed class SoundProfile
    {
        public string Id { get; set; } = "";
        public string Name { get; set; } = "";
        public Dictionary<string, string>? AutomaticRules { get; set; }
        public Dictionary<string, string>? SeverityDefaults { get; set; }
        public string Waveform { get; set; } = "Sine";
        public double Amplitude { get; set; } = 0.38;
        public double HarmonicRatio { get; set; } = 0.18;
        public double ModulationFrequency { get; set; }
        public double ModulationDepth { get; set; }
        public List<SoundNote> Notes { get; set; } = new();
    }

    internal sealed class SoundNote
    {
        public double Frequency { get; set; }
        public int DurationMilliseconds { get; set; }
    }
}
