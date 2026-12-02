// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/AlertSpeechService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Local speech queue coordinating Piper neural TTS and Windows SAPI synthesis.
// -----------------------------------------------------------------------------

using System.IO;
using System.Speech.Synthesis;
using HUDnopy.Models;
using NAudio.Wave;
using HUDnopy.Localization;

namespace HUDnopy.Services;

/// <summary>
/// Local speech queue coordinating Piper neural TTS and Windows SAPI synthesis.
/// </summary>
public sealed class AlertSpeechService : IDisposable
{
    private const int MaxTacticalPendingRequests = 2;
    private const int MaxSequentialPendingRequests = 20;

    private readonly AlertService _alertService;
    private readonly ConfigService _configService;
    private readonly PiperTtsService _piperTts;
    private readonly Lock _queueLock = new();
    private readonly Lock _speakingNotifyLock = new();
    private readonly List<SpeechRequest> _pendingRequests = new();
    private SpeechRequest? _currentRequest;
    private bool _workerRunning;
    private bool _lastNotifiedSpeaking;
    private volatile bool _disposed;
    private HashSet<string>? _installedVoicesCache;

    private sealed class SpeechRequest(
        string Text,
        string? AlertId,
        string? NotificationId,
        AlertSeverity Severity,
        DateTimeOffset EnqueuedAtUtc,
        bool IsManualPreview,
        bool AppendSequential = false) : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();

        public string Text { get; } = Text;
        public string? AlertId { get; } = AlertId;
        public string? NotificationId { get; } = NotificationId;
        public AlertSeverity Severity { get; } = Severity;
        public DateTimeOffset EnqueuedAtUtc { get; } = EnqueuedAtUtc;
        public bool IsManualPreview { get; } = IsManualPreview;
        public bool AppendSequential { get; } = AppendSequential;
        public bool PreSynthesizing { get; set; }
        public Task<byte[]?>? PreSynthesizedWavTask { get; set; }
        public CancellationToken CancellationToken => _cts.Token;
        public bool IsCancellationRequested => _cts.IsCancellationRequested;
        private int _ctsDisposed;

        public void Cancel()
        {
            try
            {
                _cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ctsDisposed, 1) == 0)
                _cts.Dispose();
        }
    }

    public event Action<string>? SpeechFailed;
    public event Action<bool>? SpeakingStateChanged;

    private readonly object _voiceVizLock = new();
    private AudioPlaybackHelper.VoiceDspSampleProvider? _activeVoiceProvider;
    private readonly float[] _micSpectrumBands = new float[18];
    private long _lastMicSpectrumTickUtc;
    private static readonly double[] MicBandFrequenciesHz =
    {
        120, 180, 250, 340, 460, 620, 820, 1080, 1400,
        1800, 2300, 2900, 3600, 4400, 5200, 6000, 6800, 7500
    };

    /// <summary>
    /// Feeds live 16 kHz mono PCM16 microphone audio into the 18-band spectrum equalizer for voice input / hands-free visualization.
    /// </summary>
    public void UpdateMicSpectrumFromPcm16(byte[] buffer, int bytesRecorded)
    {
        if (buffer is null || bytesRecorded < 64)
            return;

        int safeBytes = Math.Min(bytesRecorded, buffer.Length);
        if (safeBytes < 64)
            return;

        int sampleCount = Math.Min(safeBytes / 2, 512);
        if (sampleCount < 32)
            return;

        const double sampleRate = 16000.0;
        Span<float> frame = stackalloc float[18];
        for (int b = 0; b < 18; b++)
        {
            double omega = 2.0 * Math.PI * MicBandFrequenciesHz[b] / sampleRate;
            double coeff = 2.0 * Math.Cos(omega);
            double sPrev = 0.0;
            double sPrev2 = 0.0;
            for (int i = 0; i < sampleCount; i++)
            {
                short sample = (short)(buffer[i * 2] | (buffer[i * 2 + 1] << 8));
                double x = sample / 32768.0;
                double s = x + coeff * sPrev - sPrev2;
                sPrev2 = sPrev;
                sPrev = s;
            }
            double power = sPrev2 * sPrev2 + sPrev * sPrev - coeff * sPrev * sPrev2;
            double mag = Math.Sqrt(Math.Max(0.0, power)) / (sampleCount * 0.5);
            // Boost speech frequencies into a responsive 0..1 visual range
            frame[b] = (float)Math.Clamp(Math.Pow(mag * 18.0, 0.72), 0.0, 1.0);
        }

        lock (_voiceVizLock)
        {
            for (int b = 0; b < 18; b++)
            {
                float target = frame[b];
                float prev = _micSpectrumBands[b];
                _micSpectrumBands[b] = target >= prev
                    ? prev * 0.25f + target * 0.75f
                    : prev * 0.65f + target * 0.35f;
            }
            _lastMicSpectrumTickUtc = Environment.TickCount64;
        }
    }

    /// <summary>
    /// Clears the live microphone equalizer state when voice capture stops.
    /// </summary>
    public void ClearMicSpectrum()
    {
        lock (_voiceVizLock)
        {
            Array.Clear(_micSpectrumBands, 0, _micSpectrumBands.Length);
            _lastMicSpectrumTickUtc = 0;
        }
    }

    /// <summary>
    /// Returns the latest 18 real-time spectrum bands (0..1) while COVAS/TTS is speaking or microphone input is active, or null if idle.
    /// </summary>
    public float[]? GetVoiceSpectrumBands()
    {
        lock (_voiceVizLock)
        {
            var ttsBands = _activeVoiceProvider?.GetSpectrumSnapshot();
            if (ttsBands is not null && ttsBands.Length > 0)
                return ttsBands;
            if (_lastMicSpectrumTickUtc > 0 && Environment.TickCount64 - _lastMicSpectrumTickUtc <= 350)
                return (float[])_micSpectrumBands.Clone();
            return null;
        }
    }

    public bool IsSpeaking
    {
        get
        {
            lock (_queueLock)
                return _workerRunning || _currentRequest is not null;
        }
    }

    public AlertSpeechService(AlertService alertService, ConfigService configService, PiperTtsService piperTts)
    {
        _alertService = alertService;
        _configService = configService;
        _piperTts = piperTts;
        _alertService.AlertTriggered += OnAlertTriggered;
        _alertService.AlertsChanged += OnAlertsChanged;
    }

    public IReadOnlyList<string> GetInstalledVoiceNames()
    {
        try
        {
            using var synthesizer = new SpeechSynthesizer();
            string[] names = synthesizer.GetInstalledVoices()
                .Where(voice => voice.Enabled)
                .Select(voice => voice.VoiceInfo.Name)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
            _installedVoicesCache = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            return names;
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or PlatformNotSupportedException or
                System.Runtime.InteropServices.COMException)
        {
            string msg = string.Format(SettingsTranslations.ForLanguage(_configService.Current.InterfaceLanguage)["voicesQueryError"], exception.Message);
            AppDiagnosticsLogger.Warn("Speech", msg);
            SpeechFailed?.Invoke(msg);
            return Array.Empty<string>();
        }
    }

    public void SpeakTest()
    {
        EnqueueSpeech(new SpeechRequest(
            AlertControlTranslations.ForLanguage(_configService.Current.InterfaceLanguage)["speechTest"],
            AlertId: null,
            NotificationId: null,
            Severity: AlertSeverity.Critical,
            EnqueuedAtUtc: DateTimeOffset.UtcNow,
            IsManualPreview: true));
    }

    public void SpeakPreview(AlertDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        string language = _configService.Current.InterfaceLanguage;
        EnqueueSpeech(new SpeechRequest(
            AlertSpeechTranslations.FormatPreview(definition, _configService.Current, language),
            AlertId: definition.Id,
            NotificationId: null,
            Severity: AlertSeverity.Critical,
            EnqueuedAtUtc: DateTimeOffset.UtcNow,
            IsManualPreview: true));
    }

    public void SpeakCustomText(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        EnqueueSpeech(new SpeechRequest(
            text.Trim(),
            AlertId: null,
            NotificationId: null,
            Severity: AlertSeverity.Information,
            EnqueuedAtUtc: DateTimeOffset.UtcNow,
            IsManualPreview: true));
    }

    /// <summary>
    /// Enqueues a streamed sentence from COVAS AI. The first sentence interrupts any prior speech;
    /// subsequent sentences append seamlessly in FIFO order without cutting off the previous sentence.
    /// </summary>
    public void SpeakStreamSentence(string text, bool interruptPrevious)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        EnqueueSpeech(new SpeechRequest(
            text.Trim(),
            AlertId: null,
            NotificationId: null,
            Severity: AlertSeverity.Information,
            EnqueuedAtUtc: DateTimeOffset.UtcNow,
            IsManualPreview: interruptPrevious,
            AppendSequential: !interruptPrevious));
    }

    private static void CancelAndDisposeRequest(SpeechRequest req)
    {
        req.Cancel();
        if (req.PreSynthesizing)
            return;
        var preTask = req.PreSynthesizedWavTask;
        if (preTask is not null && !preTask.IsCompleted)
        {
            _ = preTask.ContinueWith(static (_, state) =>
            {
                ((SpeechRequest)state!).Dispose();
            }, req, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        else
        {
            req.Dispose();
        }
    }

    public void StopSpeaking()
    {
        lock (_queueLock)
        {
            foreach (var req in _pendingRequests)
                CancelAndDisposeRequest(req);
            _pendingRequests.Clear();
            _currentRequest?.Cancel();
        }
    }

    private void OnAlertTriggered(AlertNotification alert, AlertChannelPreferences preferences)
    {
        if (preferences.VoiceEnabled)
        {
            string language = _configService.Current.InterfaceLanguage;
            EnqueueSpeech(new SpeechRequest(
                AlertSpeechTranslations.FormatAlert(alert, language),
                AlertId: alert.AlertId,
                NotificationId: alert.Id,
                Severity: alert.Severity,
                EnqueuedAtUtc: DateTimeOffset.UtcNow,
                IsManualPreview: false));
        }
    }

    private void OnAlertsChanged()
    {
        if (!string.Equals(GetQueueMode(), "tactical", StringComparison.Ordinal))
            return;

        lock (_queueLock)
        {
            for (int i = _pendingRequests.Count - 1; i >= 0; i--)
            {
                var req = _pendingRequests[i];
                if (!req.IsManualPreview && !req.AppendSequential &&
                    !_alertService.IsAlertStillRelevant(req.AlertId, req.NotificationId))
                {
                    CancelAndDisposeRequest(req);
                    _pendingRequests.RemoveAt(i);
                }
            }
        }
    }

    private string GetQueueMode() =>
        _configService.Current.SpeechQueueMode is "immediate" or "sequential"
            ? _configService.Current.SpeechQueueMode
            : "tactical";

    private TimeSpan GetTransientExpiration() =>
        TimeSpan.FromSeconds(Math.Clamp(_configService.Current.SpeechQueueExpirationSeconds, 2, 15));

    private void ClearPendingRequestsLocked()
    {
        foreach (var req in _pendingRequests)
            CancelAndDisposeRequest(req);
        _pendingRequests.Clear();
    }

    private void RemovePendingRequestsLocked(Predicate<SpeechRequest> match)
    {
        for (int i = _pendingRequests.Count - 1; i >= 0; i--)
        {
            if (match(_pendingRequests[i]))
            {
                CancelAndDisposeRequest(_pendingRequests[i]);
                _pendingRequests.RemoveAt(i);
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _alertService.AlertTriggered -= OnAlertTriggered;
        _alertService.AlertsChanged -= OnAlertsChanged;
        StopSpeaking();
    }

    private void NotifySpeakingState()
    {
        lock (_speakingNotifyLock)
        {
            bool active;
            lock (_queueLock)
                active = _workerRunning;
            if (active == _lastNotifiedSpeaking)
                return;
            _lastNotifiedSpeaking = active;
            try
            {
                SpeakingStateChanged?.Invoke(active);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("AlertSpeech", $"SpeakingStateChanged listener error: {ex.Message}");
            }
        }
    }

    private void EnqueueSpeech(SpeechRequest request)
    {
        if (_disposed || AudioPlaybackHelper.ComputeChannelGain(_configService.Current, "voice") <= 0.001f)
        {
            request.Dispose();
            return;
        }

        bool startWorker = false;
        SpeechRequest? requestToCancel = null;
        string mode = GetQueueMode();

        lock (_queueLock)
        {
            if (request.AppendSequential)
            {
                _pendingRequests.Add(request);
            }
            else if (request.IsManualPreview || mode == "immediate")
            {
                ClearPendingRequestsLocked();
                _pendingRequests.Add(request);
                requestToCancel = _currentRequest;
            }
            else if (mode == "sequential")
            {
                _pendingRequests.Add(request);
                while (_pendingRequests.Count > MaxSequentialPendingRequests)
                {
                    CancelAndDisposeRequest(_pendingRequests[0]);
                    _pendingRequests.RemoveAt(0);
                }
            }
            else
            {
                // Tactical mode: if critical fuel arrives, discard any pending low-fuel alert
                if (string.Equals(request.AlertId, "fuel-critical", StringComparison.OrdinalIgnoreCase))
                {
                    RemovePendingRequestsLocked(r =>
                        string.Equals(r.AlertId, "fuel-low", StringComparison.OrdinalIgnoreCase));
                }

                // Deduplication by alert type (Latest-Wins): replace any pending item with the same AlertId
                if (!string.IsNullOrEmpty(request.AlertId))
                {
                    RemovePendingRequestsLocked(r =>
                        !r.IsManualPreview &&
                        string.Equals(r.AlertId, request.AlertId, StringComparison.OrdinalIgnoreCase));
                }

                _pendingRequests.Add(request);
                // Ordenar por severidad descendente (Critical > Warning > Information) y luego por llegada
                _pendingRequests.Sort(static (a, b) =>
                {
                    int sev = b.Severity.CompareTo(a.Severity);
                    return sev != 0 ? sev : a.EnqueuedAtUtc.CompareTo(b.EnqueuedAtUtc);
                });

                // Cap maximum queue size by discarding lowest-priority / oldest items
                while (_pendingRequests.Count > MaxTacticalPendingRequests)
                {
                    int lastIndex = _pendingRequests.Count - 1;
                    CancelAndDisposeRequest(_pendingRequests[lastIndex]);
                    _pendingRequests.RemoveAt(lastIndex);
                }

                // Interrupt current speech if the new alert has higher severity or escalates from fuel-low to fuel-critical
                if (_currentRequest is { IsManualPreview: false } current &&
                    (request.Severity > current.Severity ||
                     (string.Equals(current.AlertId, "fuel-low", StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(request.AlertId, "fuel-critical", StringComparison.OrdinalIgnoreCase))))
                {
                    requestToCancel = current;
                }
            }

            if (!_workerRunning)
            {
                _workerRunning = true;
                startWorker = true;
            }
        }

        requestToCancel?.Cancel();

        if (startWorker)
        {
            _ = Task.Run(ProcessQueueAsync);
        }
    }

    private async Task ProcessQueueAsync()
    {
        try
        {
            NotifySpeakingState();
            while (!_disposed)
            {
                SpeechRequest? next = null;
                lock (_queueLock)
                {
                    while (_pendingRequests.Count > 0)
                    {
                        var candidate = _pendingRequests[0];
                        _pendingRequests.RemoveAt(0);
                        if (IsRequestValidToSpeak(candidate))
                        {
                            next = candidate;
                            _currentRequest = candidate;
                            break;
                        }
                        CancelAndDisposeRequest(candidate);
                    }

                    if (next is null)
                    {
                        _currentRequest = null;
                        break;
                    }
                }

                try
                {
                    await SpeakSingleAsync(next).ConfigureAwait(false);
                }
                finally
                {
                    CancelAndDisposeRequest(next);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppDiagnosticsLogger.Warn("AlertSpeech", $"Speech queue worker error: {ex.Message}");
        }
        finally
        {
            bool restart = false;
            lock (_queueLock)
            {
                _currentRequest = null;
                if (!_disposed && _pendingRequests.Count > 0)
                    restart = true;
                else
                    _workerRunning = false;
            }

            if (restart)
                _ = Task.Run(ProcessQueueAsync);
            else
                NotifySpeakingState();
        }
    }

    private void TryPreSynthesizeNextQueued()
    {
        if (_disposed || !string.Equals(_configService.Current.SpeechEngine, "piper", StringComparison.OrdinalIgnoreCase))
            return;

        SpeechRequest? upcoming = null;
        CancellationToken upcomingToken = CancellationToken.None;
        lock (_queueLock)
        {
            if (_pendingRequests.Count > 0)
            {
                var candidate = _pendingRequests[0];
                if (candidate.PreSynthesizedWavTask is null && !candidate.PreSynthesizing && !candidate.IsCancellationRequested)
                {
                    candidate.PreSynthesizing = true;
                    upcoming = candidate;
                    upcomingToken = candidate.CancellationToken;
                }
            }
        }

        if (upcoming is null)
            return;

        Task<byte[]?> synthTask;
        try
        {
            string voiceId = _configService.Current.PiperVoiceId;
            string lang = _configService.Current.InterfaceLanguage;
            int rate = Math.Clamp(_configService.Current.SpeechRate, -5, 5);
            synthTask = _piperTts.TrySynthesizeWavAsync(upcoming.Text, voiceId, lang, rate, upcomingToken);
        }
        catch
        {
            synthTask = Task.FromResult<byte[]?>(null);
        }

        bool shouldDisposeOnComplete = false;
        lock (_queueLock)
        {
            upcoming.PreSynthesizing = false;
            upcoming.PreSynthesizedWavTask ??= synthTask;
            if (upcoming.IsCancellationRequested && !_pendingRequests.Contains(upcoming))
                shouldDisposeOnComplete = true;
        }

        if (shouldDisposeOnComplete)
        {
            _ = synthTask.ContinueWith(static (t, state) =>
            {
                _ = t.Exception;
                ((SpeechRequest)state!).Dispose();
            }, upcoming, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private bool IsRequestValidToSpeak(SpeechRequest request)
    {
        if (request.IsManualPreview || request.AppendSequential || !string.Equals(GetQueueMode(), "tactical", StringComparison.Ordinal))
            return true;

        // For ship-status alerts, verify that the condition is still active
        if (AlertService.IsConditionAlert(request.AlertId))
            return _alertService.IsAlertStillRelevant(request.AlertId, request.NotificationId);

        // Si es una alerta transitoria de actividad, verificar que no haya caducado por esperar demasiado en cola
        return DateTimeOffset.UtcNow - request.EnqueuedAtUtc <= GetTransientExpiration();
    }

    private async Task SpeakSingleAsync(SpeechRequest request)
    {
        if (_disposed || request.IsCancellationRequested)
            return;

        float initialGain = AudioPlaybackHelper.ComputeChannelGain(_configService.Current, "voice");
        if (initialGain <= 0.001f)
            return;

        string selectedVoice = _configService.Current.SpeechVoiceName;
        int speechRate = Math.Clamp(_configService.Current.SpeechRate, -5, 5);

        try
        {
            using var audioStream = new MemoryStream();
            bool synthesizedWithPiper = false;

            if (string.Equals(_configService.Current.SpeechEngine, "piper", StringComparison.OrdinalIgnoreCase))
            {
                byte[]? piperWav = request.PreSynthesizedWavTask is not null
                    ? await request.PreSynthesizedWavTask.ConfigureAwait(false)
                    : await _piperTts.TrySynthesizeWavAsync(
                        request.Text,
                        _configService.Current.PiperVoiceId,
                        _configService.Current.InterfaceLanguage,
                        speechRate,
                        request.CancellationToken).ConfigureAwait(false);
                if (piperWav is { Length: > 44 })
                {
                    await audioStream.WriteAsync(piperWav, request.CancellationToken).ConfigureAwait(false);
                    synthesizedWithPiper = true;
                }
                else if (!string.IsNullOrWhiteSpace(_piperTts.LastError))
                {
                    string msg = $"{_piperTts.LastError} (usando Windows SAPI)";
                    AppDiagnosticsLogger.Warn("Speech", msg);
                    SpeechFailed?.Invoke(msg);
                }
            }

            if (!synthesizedWithPiper)
            {
                using (var synthesizer = new SpeechSynthesizer())
                {
                    if (!string.IsNullOrWhiteSpace(selectedVoice))
                    {
                        var knownVoices = _installedVoicesCache;
                        bool voiceExists = knownVoices != null
                            ? knownVoices.Contains(selectedVoice)
                            : synthesizer.GetInstalledVoices().Any(voice =>
                                voice.Enabled && string.Equals(
                                    voice.VoiceInfo.Name,
                                    selectedVoice,
                                    StringComparison.OrdinalIgnoreCase));
                        if (!voiceExists)
                        {
                            throw new InvalidOperationException(string.Format(
                                SettingsTranslations.ForLanguage(_configService.Current.InterfaceLanguage)["voiceUnavailable"], selectedVoice));
                        }

                        synthesizer.SelectVoice(selectedVoice);
                    }

                    if (request.IsCancellationRequested)
                        return;

                    synthesizer.Rate = speechRate;
                    synthesizer.SetOutputToWaveStream(audioStream);
                    synthesizer.Speak(request.Text);
                    synthesizer.SetOutputToNull();
                }
            }

            if (request.IsCancellationRequested || _disposed || audioStream.Length <= 44)
                return;

            audioStream.Position = 0;
            float voiceGain = AudioPlaybackHelper.ComputeChannelGain(_configService.Current, "voice");
            if (voiceGain <= 0.001f)
                return;

            // Now that the current sentence has finished synthesizing, pre-synthesize the next queued sentence outside _queueLock
            TryPreSynthesizeNextQueued();

            using var reader = new WaveFileReader(audioStream);
            var voiceDsp = new AudioPlaybackHelper.VoiceDspSampleProvider(
                reader.ToSampleProvider(),
                _configService.Current.AudioVoiceDspMode,
                voiceGain,
                _configService.Current.AudioRogerBeepEnabled);

            using var output = AudioPlaybackHelper.CreateOutputPlayer(latencyMs: 80, deviceId: _configService.Current.AudioVoiceOutputDeviceId);

            var tcs = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
            output.PlaybackStopped += (_, e) => tcs.TrySetResult(e.Exception);

            object playGate = new();
            bool playCancelled = false;
            bool playInitialized = false;
            using var registration = request.CancellationToken.Register(() =>
            {
                lock (playGate)
                {
                    playCancelled = true;
                    if (playInitialized)
                    {
                        try { output.Stop(); } catch { }
                    }
                }
                tcs.TrySetResult(null);
            });

            lock (_voiceVizLock)
                _activeVoiceProvider = voiceDsp;
            try
            {
                lock (playGate)
                {
                    if (playCancelled || request.IsCancellationRequested || _disposed)
                        return;
                    output.Init(voiceDsp);
                    playInitialized = true;
                    output.Play();
                }

                Exception? playError = await tcs.Task.ConfigureAwait(false);
                if (playError != null && !request.IsCancellationRequested)
                    throw playError;
            }
            finally
            {
                lock (_voiceVizLock)
                {
                    if (ReferenceEquals(_activeVoiceProvider, voiceDsp))
                        _activeVoiceProvider = null;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal cancellation due to priority preemption or a new manual test.
        }
        catch (Exception exception)
        {
            if (!request.IsCancellationRequested)
            {
                string msg = string.Format(SettingsTranslations.ForLanguage(_configService.Current.InterfaceLanguage)["speechError"], exception.Message);
                AppDiagnosticsLogger.Warn("Speech", msg);
                SpeechFailed?.Invoke(msg);
            }
        }
    }
}
