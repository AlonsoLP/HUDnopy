// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Audio/AlertSpeechService.cs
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
    private readonly List<SpeechRequest> _pendingRequests = new();
    private SpeechRequest? _currentRequest;
    private bool _workerRunning;
    private bool _lastNotifiedSpeaking;
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    private volatile HashSet<string>? _installedVoicesCache;

    private sealed class SpeechRequest(
        string Text,
        string? AlertId,
        string? NotificationId,
        AlertSeverity Severity,
        DateTimeOffset EnqueuedAtUtc,
        bool IsManualPreview,
        bool AppendSequential = false,
        string? DspModeOverride = null,
        string? PiperVoiceIdOverride = null) : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();

        public string Text { get; set; } = Text;
        public string? AlertId { get; } = AlertId;
        public string? NotificationId { get; } = NotificationId;
        public AlertSeverity Severity { get; } = Severity;
        public DateTimeOffset EnqueuedAtUtc { get; } = EnqueuedAtUtc;
        public bool IsManualPreview { get; } = IsManualPreview;
        public bool AppendSequential { get; } = AppendSequential;
        public string? DspModeOverride { get; } = DspModeOverride;
        public string? PiperVoiceIdOverride { get; } = PiperVoiceIdOverride;
        public bool PreSynthesizing { get; set; }
        public bool PendingDispose { get; set; }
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
    /// <summary>
    /// Raised outside internal locks whenever a speech clip has been synthesized to a WAV buffer
    /// (enabling Web MFD TTS mirroring and headless Linux voice delivery).
    /// </summary>
    public event Action<byte[]>? SpeechAudioReady;
    /// <summary>
    /// Optional predicate indicating an external audio sink (e.g. connected Web MFD clients) is
    /// listening so synthesis runs even on platforms without local NAudio WASAPI output.
    /// </summary>
    public Func<bool>? HasExternalAudioSink { get; set; }
    public Func<string?>? EffectivePiperVoiceProvider { get; set; }
    public Func<string?>? EffectiveVoiceDspProvider { get; set; }
    public Func<string, string>? TextSanitizer { get; set; }

    internal bool CanDeliverSpeech() =>
        AudioPlaybackHelper.IsLocalOutputSupported || (HasExternalAudioSink?.Invoke() == true);

    private void RaiseSpeechAudioReady(byte[] wavBytes)
    {
        if (wavBytes.Length <= 44)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(SpeechAudioReady))
        {
            try
            {
                handler(wavBytes);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("AlertSpeech", $"SpeechAudioReady listener error: {ex.Message}");
            }
        }
    }

    internal string ResolveEffectivePiperVoiceId(string? overrideVoiceId = null)
    {
        string configuredVoice;
        lock (ConfigService.StateSyncRoot)
            configuredVoice = _configService.Current.PiperVoiceId;

        string candidate = !string.IsNullOrWhiteSpace(overrideVoiceId)
            ? overrideVoiceId.Trim()
            : (EffectivePiperVoiceProvider?.Invoke()?.Trim() ?? configuredVoice);
        if (string.IsNullOrWhiteSpace(candidate) ||
            candidate.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return configuredVoice;
        }
        // Never stall or download silently: fall back to global configured voice if profile voice is not installed
        return _piperTts.IsVoiceInstalled(candidate) ? candidate : configuredVoice;
    }

    internal string ResolveEffectiveVoiceDspMode(string? overrideDspMode = null)
    {
        string? raw = !string.IsNullOrWhiteSpace(overrideDspMode)
            ? overrideDspMode
            : EffectiveVoiceDspProvider?.Invoke();
        if (!string.IsNullOrWhiteSpace(raw))
            return AudioPlaybackHelper.NormalizeVoiceDspMode(raw);
        lock (ConfigService.StateSyncRoot)
            return _configService.Current.AudioVoiceDspMode;
    }

    private readonly Lock _voiceVizLock = new();
    private AudioPlaybackHelper.VoiceDspSampleProvider? _activeVoiceProvider;
    private readonly float[] _micSpectrumBands = new float[18];
    private long _lastMicSpectrumTickUtc;
    private static readonly double[] MicBandFrequenciesHz =
    {
        120, 180, 250, 340, 460, 620, 820, 1080, 1400,
        1800, 2300, 2900, 3600, 4400, 5200, 6000, 6800, 7500
    };
    private static readonly double[] MicBandGoertzelCoeffs = CreateGoertzelCoeffs(MicBandFrequenciesHz, 16000.0);

    private static double[] CreateGoertzelCoeffs(double[] frequenciesHz, double sampleRate)
    {
        var coeffs = new double[frequenciesHz.Length];
        for (int i = 0; i < frequenciesHz.Length; i++)
            coeffs[i] = 2.0 * Math.Cos(2.0 * Math.PI * frequenciesHz[i] / sampleRate);
        return coeffs;
    }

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

        Span<double> samples = stackalloc double[sampleCount];
        for (int i = 0; i < sampleCount; i++)
        {
            short pcm = (short)(buffer[i * 2] | (buffer[i * 2 + 1] << 8));
            samples[i] = pcm / 32768.0;
        }

        double invHalfSamples = 1.0 / (sampleCount * 0.5);
        Span<float> frame = stackalloc float[18];
        for (int b = 0; b < 18; b++)
        {
            double coeff = MicBandGoertzelCoeffs[b];
            double sPrev = 0.0;
            double sPrev2 = 0.0;
            for (int i = 0; i < sampleCount; i++)
            {
                double s = samples[i] + coeff * sPrev - sPrev2;
                sPrev2 = sPrev;
                sPrev = s;
            }
            double power = sPrev2 * sPrev2 + sPrev * sPrev - coeff * sPrev * sPrev2;
            double mag = Math.Sqrt(Math.Max(0.0, power)) * invHalfSamples;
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
        AudioPlaybackHelper.VoiceDspSampleProvider? provider;
        lock (_voiceVizLock)
            provider = _activeVoiceProvider;

        if (provider is not null)
        {
            var ttsBands = provider.GetSpectrumSnapshot();
            if (ttsBands.Length > 0)
                return ttsBands;
        }

        lock (_voiceVizLock)
        {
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
        if (!OperatingSystem.IsWindows())
            return Array.Empty<string>();

        try
        {
            using var synthesizer = new SpeechSynthesizer();
            string[] names = synthesizer.GetInstalledVoices()
                .Where(static voice => OperatingSystem.IsWindows() && voice.Enabled)
                .Select(static voice => OperatingSystem.IsWindows() ? (voice.VoiceInfo.Name ?? "") : "")
                .Where(static name => !string.IsNullOrEmpty(name))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
            var cache = new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
            _installedVoicesCache = cache;
            return names;
        }
        catch (Exception exception) when (
            exception is InvalidOperationException or PlatformNotSupportedException or
                System.Runtime.InteropServices.COMException)
        {
            string language;
            lock (ConfigService.StateSyncRoot)
                language = _configService.Current.InterfaceLanguage;
            string msg = string.Format(SettingsTranslations.ForLanguage(language)["voicesQueryError"], exception.Message);
            AppDiagnosticsLogger.Warn("Speech", msg);
            RaiseSpeechFailed(msg);
            return Array.Empty<string>();
        }
    }

    public void SpeakTest()
    {
        if (IsDisposed)
            return;
        string language;
        lock (ConfigService.StateSyncRoot)
            language = _configService.Current.InterfaceLanguage;
        EnqueueSpeech(new SpeechRequest(
            AlertControlTranslations.ForLanguage(language)["speechTest"],
            AlertId: null,
            NotificationId: null,
            Severity: AlertSeverity.Critical,
            EnqueuedAtUtc: DateTimeOffset.UtcNow,
            IsManualPreview: true));
    }

    public void SpeakPreview(AlertDefinition definition)
    {
        ArgumentNullException.ThrowIfNull(definition);
        if (IsDisposed)
            return;
        string text;
        lock (ConfigService.StateSyncRoot)
        {
            string language = _configService.Current.InterfaceLanguage;
            text = AlertSpeechTranslations.FormatPreview(definition, _configService.Current, language);
        }
        EnqueueSpeech(new SpeechRequest(
            text,
            AlertId: definition.Id,
            NotificationId: null,
            Severity: AlertSeverity.Critical,
            EnqueuedAtUtc: DateTimeOffset.UtcNow,
            IsManualPreview: true));
    }

    public void SpeakCustomText(string text, string? dspModeOverride = null, string? piperVoiceIdOverride = null)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(text))
            return;
        EnqueueSpeech(new SpeechRequest(
            text.Trim(),
            AlertId: null,
            NotificationId: null,
            Severity: AlertSeverity.Information,
            EnqueuedAtUtc: DateTimeOffset.UtcNow,
            IsManualPreview: true,
            DspModeOverride: dspModeOverride,
            PiperVoiceIdOverride: piperVoiceIdOverride));
    }

    /// <summary>
    /// Enqueues a streamed sentence from COVAS AI. The first sentence interrupts any prior speech;
    /// subsequent sentences append seamlessly in FIFO order without cutting off the previous sentence.
    /// </summary>
    public void SpeakStreamSentence(string text, bool interruptPrevious, string? dspModeOverride = null, string? piperVoiceIdOverride = null)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(text))
            return;
        EnqueueSpeech(new SpeechRequest(
            text.Trim(),
            AlertId: null,
            NotificationId: null,
            Severity: AlertSeverity.Information,
            EnqueuedAtUtc: DateTimeOffset.UtcNow,
            IsManualPreview: interruptPrevious,
            AppendSequential: !interruptPrevious,
            DspModeOverride: dspModeOverride,
            PiperVoiceIdOverride: piperVoiceIdOverride));
    }

    private void CancelAndDisposeRequest(SpeechRequest req)
    {
        req.Cancel();
        Task<byte[]?>? preTask;
        lock (_queueLock)
        {
            if (req.PreSynthesizing)
            {
                req.PendingDispose = true;
                return;
            }
            preTask = req.PreSynthesizedWavTask;
        }

        if (preTask is not null && !preTask.IsCompleted)
        {
            _ = preTask.ContinueWith(static (t, state) =>
            {
                _ = t.Exception;
                ((SpeechRequest)state!).Dispose();
            }, req, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
        else
        {
            if (preTask is { IsFaulted: true })
                _ = preTask.Exception;
            req.Dispose();
        }
    }

    private void CancelAndDisposeAll(List<SpeechRequest>? requests)
    {
        if (requests is null || requests.Count == 0)
            return;
        foreach (var req in requests)
            CancelAndDisposeRequest(req);
    }

    public void StopSpeaking()
    {
        List<SpeechRequest>? toCancel = null;
        SpeechRequest? current;
        lock (_queueLock)
        {
            if (_pendingRequests.Count > 0)
            {
                toCancel = new List<SpeechRequest>(_pendingRequests);
                _pendingRequests.Clear();
            }
            current = _currentRequest;
        }

        CancelAndDisposeAll(toCancel);
        current?.Cancel();
    }

    private void OnAlertTriggered(AlertNotification alert, AlertChannelPreferences preferences)
    {
        if (preferences.VoiceEnabled)
        {
            string language;
            lock (ConfigService.StateSyncRoot)
                language = _configService.Current.InterfaceLanguage;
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

        List<SpeechRequest>? candidates = null;
        lock (_queueLock)
        {
            for (int i = 0; i < _pendingRequests.Count; i++)
            {
                var req = _pendingRequests[i];
                if (!req.IsManualPreview && !req.AppendSequential)
                    (candidates ??= new List<SpeechRequest>()).Add(req);
            }
        }

        if (candidates is null)
            return;

        HashSet<SpeechRequest>? obsoleteSet = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            var req = candidates[i];
            if (!_alertService.IsAlertStillRelevant(req.AlertId, req.NotificationId))
                (obsoleteSet ??= new HashSet<SpeechRequest>(ReferenceEqualityComparer.Instance)).Add(req);
        }

        if (obsoleteSet is null)
            return;

        List<SpeechRequest>? obsolete = null;
        lock (_queueLock)
        {
            for (int i = _pendingRequests.Count - 1; i >= 0; i--)
            {
                var req = _pendingRequests[i];
                if (obsoleteSet.Contains(req))
                {
                    (obsolete ??= new List<SpeechRequest>()).Add(req);
                    _pendingRequests.RemoveAt(i);
                }
            }
        }

        CancelAndDisposeAll(obsolete);
    }

    private string GetQueueMode()
    {
        lock (ConfigService.StateSyncRoot)
        {
            return _configService.Current.SpeechQueueMode is "immediate" or "sequential"
                ? _configService.Current.SpeechQueueMode
                : "tactical";
        }
    }

    private (string Mode, TimeSpan TransientExpiration) ReadQueueValidationSettings()
    {
        lock (ConfigService.StateSyncRoot)
        {
            string mode = _configService.Current.SpeechQueueMode is "immediate" or "sequential"
                ? _configService.Current.SpeechQueueMode
                : "tactical";
            var expiration = TimeSpan.FromSeconds(Math.Clamp(_configService.Current.SpeechQueueExpirationSeconds, 2, 15));
            return (mode, expiration);
        }
    }

    private void ClearPendingRequestsLocked(List<SpeechRequest> removed)
    {
        if (_pendingRequests.Count == 0)
            return;
        removed.AddRange(_pendingRequests);
        _pendingRequests.Clear();
    }

    private void RemovePendingRequestsLocked(Predicate<SpeechRequest> match, List<SpeechRequest> removed)
    {
        for (int i = _pendingRequests.Count - 1; i >= 0; i--)
        {
            if (match(_pendingRequests[i]))
            {
                removed.Add(_pendingRequests[i]);
                _pendingRequests.RemoveAt(i);
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        _alertService.AlertTriggered -= OnAlertTriggered;
        _alertService.AlertsChanged -= OnAlertsChanged;
        StopSpeaking();
    }

    private void NotifySpeakingState()
    {
        bool? notifyActive = null;
        lock (_queueLock)
        {
            bool active = _workerRunning;
            if (active != _lastNotifiedSpeaking)
            {
                _lastNotifiedSpeaking = active;
                notifyActive = active;
            }
        }

        if (notifyActive is bool activeState)
        {
            foreach (var handler in Delegate.EnumerateInvocationList(SpeakingStateChanged))
            {
                try
                {
                    handler(activeState);
                }
                catch (Exception ex)
                {
                    AppDiagnosticsLogger.Warn("AlertSpeech", $"SpeakingStateChanged listener error: {ex.Message}");
                }
            }
        }
    }

    private void RaiseSpeechFailed(string msg)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(SpeechFailed))
        {
            try
            {
                handler(msg);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("AlertSpeech", $"SpeechFailed listener error: {ex.Message}");
            }
        }
    }

    private void EnqueueSpeech(SpeechRequest request)
    {
        if (!CanDeliverSpeech())
        {
            request.Dispose();
            return;
        }

        if (TextSanitizer is Func<string, string> sanitizer && !string.IsNullOrWhiteSpace(request.Text))
        {
            string cleaned = sanitizer(request.Text);
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                request.Dispose();
                return;
            }
            request.Text = cleaned;
        }

        float voiceGainCheck;
        lock (ConfigService.StateSyncRoot)
            voiceGainCheck = AudioPlaybackHelper.ComputeChannelGain(_configService.Current, "voice");
        if (IsDisposed || voiceGainCheck <= 0.001f)
        {
            request.Dispose();
            return;
        }

        bool startWorker = false;
        bool rejectedDisposed = false;
        SpeechRequest? requestToCancel = null;
        List<SpeechRequest>? evicted = null;
        string mode = GetQueueMode();

        lock (_queueLock)
        {
            if (IsDisposed)
            {
                rejectedDisposed = true;
            }
            else if (request.AppendSequential)
            {
                _pendingRequests.Add(request);
                int seqCount = _pendingRequests.Count(static r => r.AppendSequential);
                while (seqCount > MaxSequentialPendingRequests)
                {
                    int oldestSeqIdx = _pendingRequests.FindIndex(static r => r.AppendSequential);
                    if (oldestSeqIdx < 0)
                        break;
                    (evicted ??= new List<SpeechRequest>()).Add(_pendingRequests[oldestSeqIdx]);
                    _pendingRequests.RemoveAt(oldestSeqIdx);
                    seqCount--;
                }
            }
            else if (request.IsManualPreview || mode == "immediate")
            {
                evicted ??= new List<SpeechRequest>();
                ClearPendingRequestsLocked(evicted);
                _pendingRequests.Add(request);
                requestToCancel = _currentRequest;
            }
            else if (mode == "sequential")
            {
                _pendingRequests.Add(request);
                while (_pendingRequests.Count > MaxSequentialPendingRequests)
                {
                    (evicted ??= new List<SpeechRequest>()).Add(_pendingRequests[0]);
                    _pendingRequests.RemoveAt(0);
                }
            }
            else
            {
                // Tactical mode: if critical fuel arrives, discard any pending low-fuel alert
                if (string.Equals(request.AlertId, "fuel-critical", StringComparison.OrdinalIgnoreCase))
                {
                    evicted ??= new List<SpeechRequest>();
                    RemovePendingRequestsLocked(r =>
                        !r.IsManualPreview && !r.AppendSequential &&
                        string.Equals(r.AlertId, "fuel-low", StringComparison.OrdinalIgnoreCase), evicted);
                }

                // Deduplication by alert type (Latest-Wins): replace any pending item with the same AlertId
                if (!string.IsNullOrEmpty(request.AlertId))
                {
                    evicted ??= new List<SpeechRequest>();
                    RemovePendingRequestsLocked(r =>
                        !r.IsManualPreview && !r.AppendSequential &&
                        string.Equals(r.AlertId, request.AlertId, StringComparison.OrdinalIgnoreCase), evicted);
                }

                _pendingRequests.Add(request);
                // Keep Critical tactical alerts first, preserve streamed COVAS/manual FIFO order, then Warning/Info by severity/arrival
                _pendingRequests.Sort(static (a, b) =>
                {
                    int rankA = GetTacticalQueueRank(a);
                    int rankB = GetTacticalQueueRank(b);
                    int cmp = rankA.CompareTo(rankB);
                    if (cmp != 0)
                        return cmp;
                    return a.EnqueuedAtUtc.CompareTo(b.EnqueuedAtUtc);
                });

                // Cap tactical alerts only — never evict queued COVAS AppendSequential sentences or manual previews
                int tacticalCount = _pendingRequests.Count(static r => !r.IsManualPreview && !r.AppendSequential);
                while (tacticalCount > MaxTacticalPendingRequests)
                {
                    int dropIdx = _pendingRequests.FindLastIndex(static r => !r.IsManualPreview && !r.AppendSequential);
                    if (dropIdx < 0)
                        break;
                    (evicted ??= new List<SpeechRequest>()).Add(_pendingRequests[dropIdx]);
                    _pendingRequests.RemoveAt(dropIdx);
                    tacticalCount--;
                }

                // Interrupt current speech if the new alert has higher severity or escalates from fuel-low to fuel-critical;
                // only Critical alerts may interrupt streamed COVAS AppendSequential speech.
                if (_currentRequest is { IsManualPreview: false } current &&
                    (!current.AppendSequential || request.Severity == AlertSeverity.Critical) &&
                    (request.Severity > current.Severity ||
                     (string.Equals(current.AlertId, "fuel-low", StringComparison.OrdinalIgnoreCase) &&
                      string.Equals(request.AlertId, "fuel-critical", StringComparison.OrdinalIgnoreCase))))
                {
                    requestToCancel = current;
                }
            }

            if (!IsDisposed && !_workerRunning)
            {
                _workerRunning = true;
                startWorker = true;
            }
        }

        if (rejectedDisposed)
        {
            request.Dispose();
            return;
        }

        CancelAndDisposeAll(evicted);
        requestToCancel?.Cancel();

        if (startWorker)
        {
            _ = Task.Run(ProcessQueueAsync);
        }
        else if (request.AppendSequential)
        {
            TryPreSynthesizeNextQueued();
        }
    }

    private static int GetTacticalQueueRank(SpeechRequest req)
    {
        if (req.Severity == AlertSeverity.Critical && !req.IsManualPreview && !req.AppendSequential)
            return 0;
        if (req.IsManualPreview || req.AppendSequential)
            return 1;
        return req.Severity == AlertSeverity.Warning ? 2 : 3;
    }

    private async Task ProcessQueueAsync()
    {
        try
        {
            NotifySpeakingState();
            while (!IsDisposed)
            {
                var (queueMode, transientExpiration) = ReadQueueValidationSettings();
                SpeechRequest? next = null;
                while (!IsDisposed)
                {
                    SpeechRequest? candidate = null;
                    lock (_queueLock)
                    {
                        if (_pendingRequests.Count == 0)
                        {
                            _currentRequest = null;
                            break;
                        }
                        candidate = _pendingRequests[0];
                        _pendingRequests.RemoveAt(0);
                        _currentRequest = candidate;
                    }

                    if (candidate.IsCancellationRequested || IsDisposed ||
                        !IsRequestValidToSpeak(candidate, queueMode, transientExpiration))
                    {
                        lock (_queueLock)
                        {
                            if (ReferenceEquals(_currentRequest, candidate))
                                _currentRequest = null;
                        }
                        CancelAndDisposeRequest(candidate);
                        continue;
                    }

                    next = candidate;
                    break;
                }

                if (next is null)
                    break;

                try
                {
                    await SpeakSingleAsync(next).ConfigureAwait(false);
                }
                finally
                {
                    lock (_queueLock)
                    {
                        if (ReferenceEquals(_currentRequest, next))
                            _currentRequest = null;
                    }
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
                if (!IsDisposed && _pendingRequests.Count > 0)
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
        if (IsDisposed || !CanDeliverSpeech())
            return;

        string speechEngine;
        string lang;
        int rate;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            speechEngine = cfg.SpeechEngine;
            lang = cfg.InterfaceLanguage;
            rate = Math.Clamp(cfg.SpeechRate, -5, 5);
        }
        bool usePiper = !OperatingSystem.IsWindows() || string.Equals(speechEngine, "piper", StringComparison.OrdinalIgnoreCase);
        if (!usePiper)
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
            string voiceId = ResolveEffectivePiperVoiceId(upcoming.PiperVoiceIdOverride);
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
            if (upcoming.PendingDispose ||
                (upcoming.IsCancellationRequested &&
                 !ReferenceEquals(_currentRequest, upcoming) &&
                 !_pendingRequests.Contains(upcoming)))
            {
                upcoming.PendingDispose = false;
                shouldDisposeOnComplete = true;
            }
        }

        if (shouldDisposeOnComplete)
        {
            if (!synthTask.IsCompleted)
            {
                _ = synthTask.ContinueWith(static (t, state) =>
                {
                    _ = t.Exception;
                    ((SpeechRequest)state!).Dispose();
                }, upcoming, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            else
            {
                if (synthTask.IsFaulted)
                    _ = synthTask.Exception;
                upcoming.Dispose();
            }
        }
    }

    private bool IsRequestValidToSpeak(SpeechRequest request, string queueMode, TimeSpan transientExpiration)
    {
        if (request.IsManualPreview || request.AppendSequential || !string.Equals(queueMode, "tactical", StringComparison.Ordinal))
            return true;

        // For ship-status alerts, verify that the condition is still active
        if (AlertService.IsConditionAlert(request.AlertId))
            return _alertService.IsAlertStillRelevant(request.AlertId, request.NotificationId);

        // For transient activity alerts, verify the entry has not expired while waiting in queue
        return DateTimeOffset.UtcNow - request.EnqueuedAtUtc <= transientExpiration;
    }

    private async Task SpeakSingleAsync(SpeechRequest request)
    {
        if (IsDisposed || request.IsCancellationRequested || !CanDeliverSpeech())
            return;

        float initialGain;
        string speechEngine;
        string selectedVoice;
        string interfaceLanguage;
        int speechRate;
        bool rogerBeepEnabled;
        string voiceOutputDeviceId;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            initialGain = AudioPlaybackHelper.ComputeChannelGain(cfg, "voice");
            speechEngine = cfg.SpeechEngine;
            selectedVoice = cfg.SpeechVoiceName;
            interfaceLanguage = cfg.InterfaceLanguage;
            speechRate = Math.Clamp(cfg.SpeechRate, -5, 5);
            rogerBeepEnabled = cfg.AudioRogerBeepEnabled;
            voiceOutputDeviceId = cfg.AudioVoiceOutputDeviceId;
        }
        if (initialGain <= 0.001f)
            return;

        MemoryStream? audioStream = null;
        byte[]? synthesizedWav = null;
        try
        {
            bool synthesizedWithPiper = false;

            bool usePiper = !OperatingSystem.IsWindows() || string.Equals(speechEngine, "piper", StringComparison.OrdinalIgnoreCase);
            if (usePiper)
            {
                string effectiveVoiceId = ResolveEffectivePiperVoiceId(request.PiperVoiceIdOverride);
                Task<byte[]?>? preSynthTask;
                lock (_queueLock)
                    preSynthTask = request.PreSynthesizedWavTask;
                byte[]? piperWav = preSynthTask is not null
                    ? await preSynthTask.ConfigureAwait(false)
                    : await _piperTts.TrySynthesizeWavAsync(
                        request.Text,
                        effectiveVoiceId,
                        interfaceLanguage,
                        speechRate,
                        request.CancellationToken).ConfigureAwait(false);
                if (piperWav is { Length: > 44 })
                {
                    synthesizedWav = piperWav;
                    audioStream = new MemoryStream(piperWav, writable: false);
                    synthesizedWithPiper = true;
                }
                else if (!string.IsNullOrWhiteSpace(_piperTts.LastError))
                {
                    string msg = OperatingSystem.IsWindows()
                        ? $"{_piperTts.LastError} (Windows SAPI fallback)"
                        : _piperTts.LastError;
                    AppDiagnosticsLogger.Warn("Speech", msg);
                    RaiseSpeechFailed(msg);
                }
            }

            if (!synthesizedWithPiper)
            {
                if (!OperatingSystem.IsWindows())
                    return;

                audioStream = new MemoryStream();
                using (var synthesizer = new SpeechSynthesizer())
                {
                    var knownVoices = _installedVoicesCache;
                    if (knownVoices is null)
                    {
                        string[] discovered = synthesizer.GetInstalledVoices()
                            .Where(static voice => OperatingSystem.IsWindows() && voice.Enabled)
                            .Select(static voice => OperatingSystem.IsWindows() ? (voice.VoiceInfo.Name ?? "") : "")
                            .Where(static name => !string.IsNullOrEmpty(name))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .ToArray();
                        knownVoices = new HashSet<string>(discovered, StringComparer.OrdinalIgnoreCase);
                        _installedVoicesCache = knownVoices;
                    }

                    if (!string.IsNullOrWhiteSpace(selectedVoice))
                    {
                        if (!knownVoices.Contains(selectedVoice))
                        {
                            throw new InvalidOperationException(string.Format(
                                SettingsTranslations.ForLanguage(interfaceLanguage)["voiceUnavailable"], selectedVoice));
                        }

                        synthesizer.SelectVoice(selectedVoice);
                    }

                    if (request.IsCancellationRequested)
                        return;

                    var synthGate = new Lock();
                    bool synthDisposed = false;
                    var speakTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    EventHandler<SpeakCompletedEventArgs> onCompleted = (_, e) =>
                    {
                        if (e.Error is not null)
                            speakTcs.TrySetException(e.Error);
                        else
                            speakTcs.TrySetResult();
                    };
                    synthesizer.SpeakCompleted += onCompleted;
                    using var cancelReg = request.CancellationToken.Register(() =>
                    {
                        lock (synthGate)
                        {
                            if (!synthDisposed && OperatingSystem.IsWindows())
                            {
                                try { synthesizer.SpeakAsyncCancelAll(); } catch { }
                            }
                        }
                    });

                    try
                    {
                        synthesizer.Rate = speechRate;
                        synthesizer.SetOutputToWaveStream(audioStream);
                        synthesizer.SpeakAsync(request.Text);
                        await speakTcs.Task.WaitAsync(TimeSpan.FromSeconds(45), request.CancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        synthesizer.SpeakCompleted -= onCompleted;
                        lock (synthGate)
                        {
                            if (!synthDisposed)
                            {
                                synthDisposed = true;
                                try { synthesizer.SpeakAsyncCancelAll(); } catch { }
                            }
                        }
                        try { synthesizer.SetOutputToNull(); } catch { }
                    }
                }
            }

            if (request.IsCancellationRequested || IsDisposed || audioStream is null || audioStream.Length <= 44)
                return;

            audioStream.Position = 0;
            float voiceGain;
            lock (ConfigService.StateSyncRoot)
                voiceGain = AudioPlaybackHelper.ComputeChannelGain(_configService.Current, "voice");
            if (voiceGain <= 0.001f)
                return;

            // Now that the current sentence has finished synthesizing, pre-synthesize the next queued sentence outside _queueLock
            TryPreSynthesizeNextQueued();

            if (SpeechAudioReady is not null)
                RaiseSpeechAudioReady(synthesizedWav ?? audioStream.ToArray());

            if (!AudioPlaybackHelper.IsLocalOutputSupported)
            {
                if (!CanDeliverSpeech())
                    return;
                await PaceHeadlessSpeechAsync(audioStream, request.CancellationToken).ConfigureAwait(false);
                return;
            }

            audioStream.Position = 0;
            WaveFileReader? reader = new WaveFileReader(audioStream);
            TimeSpan clipDuration = TimeSpan.Zero;
            try
            {
                clipDuration = reader.TotalTime;
                var voiceDsp = new AudioPlaybackHelper.VoiceDspSampleProvider(
                    reader.ToSampleProvider(),
                    ResolveEffectiveVoiceDspMode(request.DspModeOverride),
                    voiceGain,
                    rogerBeepEnabled);

                IWavePlayer output;
                try
                {
                    output = AudioPlaybackHelper.CreateAndInitOutputPlayer(voiceDsp, latencyMs: 80, deviceId: voiceOutputDeviceId);
                }
                catch (Exception initEx) when (!OperatingSystem.IsWindows() && HasExternalAudioSink?.Invoke() == true)
                {
                    reader.Dispose();
                    reader = null;
                    AppDiagnosticsLogger.Warn("Speech", $"Local Linux audio output unavailable ({initEx.Message}); pacing Web MFD delivery.");
                    await PaceDurationAsync(clipDuration, request.CancellationToken).ConfigureAwait(false);
                    return;
                }
                using var ownedOutput = output;

                var tcs = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
                output.PlaybackStopped += (_, e) => tcs.TrySetResult(e.Exception);

                var playGate = new Lock();
                bool playCancelled = false;
                bool playStarted = false;
                using var registration = request.CancellationToken.Register(() =>
                {
                    lock (playGate)
                    {
                        playCancelled = true;
                        if (playStarted)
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
                        if (playCancelled || request.IsCancellationRequested || IsDisposed)
                            return;
                        playStarted = true;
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
            finally
            {
                reader?.Dispose();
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
                string msg = string.Format(SettingsTranslations.ForLanguage(interfaceLanguage)["speechError"], exception.Message);
                AppDiagnosticsLogger.Warn("Speech", msg);
                RaiseSpeechFailed(msg);
            }
        }
        finally
        {
            audioStream?.Dispose();
        }
    }

    private static async Task PaceHeadlessSpeechAsync(MemoryStream audioStream, CancellationToken cancellationToken)
    {
        TimeSpan paceDuration = TimeSpan.Zero;
        try
        {
            audioStream.Position = 0;
            using var wavInfo = new WaveFileReader(audioStream);
            paceDuration = wavInfo.TotalTime;
        }
        catch
        {
        }
        await PaceDurationAsync(paceDuration, cancellationToken).ConfigureAwait(false);
    }

    private static async Task PaceDurationAsync(TimeSpan rawDuration, CancellationToken cancellationToken)
    {
        // Pace headless TTS delivery by clip duration so multi-sentence COVAS / GalNet queues
        // do not flood/evict the bounded Web MFD queue or clear SpeakingState prematurely.
        if (rawDuration <= TimeSpan.Zero)
            return;
        TimeSpan paceDuration = rawDuration > TimeSpan.FromSeconds(60)
            ? TimeSpan.FromSeconds(60)
            : rawDuration;
        await Task.Delay(paceDuration, cancellationToken).ConfigureAwait(false);
    }
}
