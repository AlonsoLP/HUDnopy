// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Audio/GalnetVoiceReaderService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Sequential local Piper/SAPI voice playlist controller for GalNet
//              articles during long supercruise journeys (Play / Pause / Next / Prev / Stop).
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Manages local Piper/SAPI TTS playlist narration over <see cref="GalnetService.Articles"/>.
/// </summary>
public sealed class GalnetVoiceReaderService : IDisposable
{
    private readonly GalnetService _galnet;
    private readonly AlertSpeechService? _alertSpeech;
    private readonly Func<string>? _getLanguage;
    private readonly Lock _sync = new();

    private bool _isPlaying;
    private bool _isPaused;
    private int _currentIndex;
    private int _dispatchingSpeechCount;
    private long _playbackGeneration;
    private GalnetPlayerSnapshot _currentSnapshot = GalnetPlayerSnapshot.Empty;
    private int _disposed;

    /// <summary>Raised outside locks whenever the player state or article list changes.</summary>
    public event Action<GalnetPlayerSnapshot>? SnapshotUpdated;

    /// <summary>Latest immutable GalNet voice playlist snapshot.</summary>
    public GalnetPlayerSnapshot CurrentSnapshot => Volatile.Read(ref _currentSnapshot);

    /// <summary>
    /// Initializes the GalNet voice player and binds to <see cref="GalnetService.ArticlesUpdated"/>.
    /// </summary>
    public GalnetVoiceReaderService(
        GalnetService galnet,
        AlertSpeechService? alertSpeech,
        Func<string>? getLanguage = null)
    {
        _galnet = galnet ?? throw new ArgumentNullException(nameof(galnet));
        _alertSpeech = alertSpeech;
        _getLanguage = getLanguage;

        _galnet.ArticlesUpdated += OnArticlesUpdated;
        if (_alertSpeech is not null)
            _alertSpeech.SpeakingStateChanged += OnAlertSpeakingStateChanged;
        RefreshSnapshot();
    }

    private IReadOnlyDictionary<string, string> Ops() =>
        OperationsTranslations.ForLanguage(_getLanguage?.Invoke() ?? "en-GB");

    /// <summary>Rebuilds the player snapshot with updated localization strings after a language change.</summary>
    public void RefreshForLanguage() => RefreshSnapshot();

    /// <summary>Starts or restarts reading a GalNet article at the specified index (or current index).</summary>
    public (bool Ok, string Message) Play(int? index = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Service disposed.");

        var articles = _galnet.Articles;
        if (articles.Count == 0)
            return (false, Ops()["galnetNoArticlesLoaded"]);

        GalnetArticle selected;
        GalnetPlayerSnapshot snap;
        long playbackGen;
        lock (_sync)
        {
            if (index is int reqIdx)
                _currentIndex = Math.Clamp(reqIdx, 0, articles.Count - 1);
            else if (_currentIndex < 0 || _currentIndex >= articles.Count)
                _currentIndex = 0;

            selected = articles[_currentIndex];
            _isPlaying = true;
            _isPaused = false;
            playbackGen = Interlocked.Increment(ref _playbackGeneration);
            _dispatchingSpeechCount++;
            snap = BuildSnapshotLocked(articles);
            Volatile.Write(ref _currentSnapshot, snap);
        }

        bool idleAfterDispatch = false;
        bool stillCurrent = true;
        try
        {
            SpeakArticleChunks(selected, playbackGen);
        }
        finally
        {
            lock (_sync)
            {
                _dispatchingSpeechCount = Math.Max(0, _dispatchingSpeechCount - 1);
                stillCurrent = Volatile.Read(ref _playbackGeneration) == playbackGen;
                if (stillCurrent && _dispatchingSpeechCount == 0 && _isPlaying && !_isPaused &&
                    _alertSpeech is not null && !_alertSpeech.IsSpeaking)
                {
                    _isPlaying = false;
                    idleAfterDispatch = true;
                    snap = BuildSnapshotLocked(articles);
                    Volatile.Write(ref _currentSnapshot, snap);
                }
            }
        }
        if (stillCurrent)
            PublishSnapshot(snap);
        var ops = Ops();
        return idleAfterDispatch
            ? (true, string.Format(CultureInfo.InvariantCulture, ops["galnetPlaybackFinishedFmt"], selected.Title))
            : (true, string.Format(CultureInfo.InvariantCulture, ops["galnetReadingFmt"], snap.CurrentIndex + 1, snap.TotalArticles, selected.Title));
    }

    /// <summary>Skips forward to the next GalNet article and begins reading immediately.</summary>
    public (bool Ok, string Message) Next()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Service disposed.");

        var articles = _galnet.Articles;
        if (articles.Count == 0)
            return (false, Ops()["galnetNoArticlesLoaded"]);

        int nextIdx;
        lock (_sync)
            nextIdx = (_currentIndex + 1) % articles.Count;

        return Play(nextIdx);
    }

    /// <summary>Moves back to the previous GalNet article and begins reading immediately.</summary>
    public (bool Ok, string Message) Previous()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Service disposed.");

        var articles = _galnet.Articles;
        if (articles.Count == 0)
            return (false, Ops()["galnetNoArticlesLoaded"]);

        int prevIdx;
        lock (_sync)
            prevIdx = (_currentIndex - 1 + articles.Count) % articles.Count;

        return Play(prevIdx);
    }

    /// <summary>Toggles between paused/idle and speaking the current GalNet article.</summary>
    public (bool Ok, string Message) TogglePause()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Service disposed.");

        var articles = _galnet.Articles;
        if (articles.Count == 0)
            return (false, Ops()["galnetNoArticlesLoaded"]);

        bool shouldSpeakNow = false;
        GalnetArticle? resumeArticle = null;
        long playbackGen = 0;
        GalnetPlayerSnapshot snap;

        lock (_sync)
        {
            if (_isPlaying && !_isPaused)
            {
                _isPaused = true;
                _isPlaying = false;
                Interlocked.Increment(ref _playbackGeneration);
            }
            else
            {
                if (_currentIndex < 0 || _currentIndex >= articles.Count)
                    _currentIndex = 0;
                _isPaused = false;
                _isPlaying = true;
                playbackGen = Interlocked.Increment(ref _playbackGeneration);
                _dispatchingSpeechCount++;
                shouldSpeakNow = true;
                resumeArticle = articles[_currentIndex];
            }

            snap = BuildSnapshotLocked(articles);
            Volatile.Write(ref _currentSnapshot, snap);
        }

        if (shouldSpeakNow && resumeArticle is not null)
        {
            bool idleAfterDispatch = false;
            bool stillCurrent = true;
            try
            {
                SpeakArticleChunks(resumeArticle, playbackGen);
            }
            finally
            {
                lock (_sync)
                {
                    _dispatchingSpeechCount = Math.Max(0, _dispatchingSpeechCount - 1);
                    stillCurrent = Volatile.Read(ref _playbackGeneration) == playbackGen;
                    if (stillCurrent && _dispatchingSpeechCount == 0 && _isPlaying && !_isPaused &&
                        _alertSpeech is not null && !_alertSpeech.IsSpeaking)
                    {
                        _isPlaying = false;
                        idleAfterDispatch = true;
                        snap = BuildSnapshotLocked(articles);
                        Volatile.Write(ref _currentSnapshot, snap);
                    }
                }
            }
            if (stillCurrent)
                PublishSnapshot(snap);
            var ops = Ops();
            return idleAfterDispatch
                ? (true, string.Format(CultureInfo.InvariantCulture, ops["galnetPlaybackFinishedFmt"], resumeArticle.Title))
                : (true, string.Format(CultureInfo.InvariantCulture, ops["galnetResumedFmt"], resumeArticle.Title));
        }

        _alertSpeech?.StopSpeaking();
        PublishSnapshot(snap);
        return (true, Ops()["galnetPausedMsg"]);
    }

    /// <summary>Stops active GalNet narration immediately.</summary>
    public (bool Ok, string Message) Stop()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Service disposed.");

        var articles = _galnet.Articles;
        GalnetPlayerSnapshot snap;
        lock (_sync)
        {
            _isPlaying = false;
            _isPaused = false;
            Interlocked.Increment(ref _playbackGeneration);
            snap = BuildSnapshotLocked(articles);
            Volatile.Write(ref _currentSnapshot, snap);
        }

        _alertSpeech?.StopSpeaking();
        PublishSnapshot(snap);
        return (true, Ops()["galnetStoppedMsg"]);
    }

    /// <summary>Builds a concise status text for COVAS voice queries.</summary>
    public string BuildVoiceSummary()
    {
        var snap = CurrentSnapshot;
        if (snap.TotalArticles == 0)
            return Ops()["galnetIdleNoArticles"];
        return snap.SummaryText;
    }

    private void OnArticlesUpdated() => RefreshSnapshot();

    private void RefreshSnapshot()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        var articles = _galnet.Articles;
        bool stopActiveSpeech = false;
        GalnetPlayerSnapshot snap;
        lock (_sync)
        {
            if (articles.Count == 0)
            {
                stopActiveSpeech = _isPlaying;
                _currentIndex = 0;
                _isPlaying = false;
                _isPaused = false;
                Interlocked.Increment(ref _playbackGeneration);
            }
            else if (_currentIndex >= articles.Count)
            {
                _currentIndex = 0;
            }
            snap = BuildSnapshotLocked(articles);
            Volatile.Write(ref _currentSnapshot, snap);
        }
        if (stopActiveSpeech)
            _alertSpeech?.StopSpeaking();
        PublishSnapshot(snap);
    }

    private void OnAlertSpeakingStateChanged(bool isSpeaking)
    {
        if (isSpeaking || Volatile.Read(ref _disposed) != 0)
            return;

        GalnetPlayerSnapshot? updated = null;
        var articles = _galnet.Articles;
        lock (_sync)
        {
            if (_dispatchingSpeechCount > 0 || !_isPlaying || _isPaused)
                return;

            _isPlaying = false;
            _isPaused = false;
            updated = BuildSnapshotLocked(articles);
            Volatile.Write(ref _currentSnapshot, updated);
        }

        PublishSnapshot(updated);
    }

    private void SpeakArticleChunks(GalnetArticle article, long playbackGeneration)
    {
        if (_alertSpeech is null)
            return;

        string fullText = $"{article.Title}. {article.Body}".Trim();
        if (string.IsNullOrEmpty(fullText))
            return;

        const int maxChunkChars = 360;
        int start = 0;
        bool isFirst = true;
        while (start < fullText.Length)
        {
            if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _playbackGeneration) != playbackGeneration)
                return;

            while (start < fullText.Length && char.IsWhiteSpace(fullText[start]))
                start++;
            if (start >= fullText.Length)
                break;

            int remaining = fullText.Length - start;
            int length = remaining;
            if (remaining > maxChunkChars)
            {
                int searchEnd = start + maxChunkChars;
                int breakAt = -1;
                for (int i = searchEnd; i > start + 80; i--)
                {
                    char c = fullText[i - 1];
                    if (c is '.' or '!' or '?' or ';' or '\n')
                    {
                        breakAt = i - start;
                        break;
                    }
                }
                if (breakAt <= 0)
                {
                    int spaceAt = fullText.LastIndexOf(' ', searchEnd, maxChunkChars);
                    breakAt = spaceAt > start ? spaceAt - start : maxChunkChars;
                }
                if (start + breakAt < fullText.Length && breakAt > 1 && char.IsHighSurrogate(fullText[start + breakAt - 1]))
                    breakAt--;
                length = breakAt;
            }

            string chunk = fullText.Substring(start, length).Trim();
            if (!string.IsNullOrEmpty(chunk))
            {
                if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _playbackGeneration) != playbackGeneration)
                    return;

                _alertSpeech.SpeakStreamSentence(chunk, interruptPrevious: isFirst);
                isFirst = false;
            }
            start += length;
        }
    }

    private GalnetPlayerSnapshot BuildSnapshotLocked(IReadOnlyList<GalnetArticle> articles)
    {
        var ops = Ops();
        if (articles.Count == 0)
        {
            return new GalnetPlayerSnapshot(
                IsPlaying: false,
                IsPaused: false,
                CurrentIndex: 0,
                TotalArticles: 0,
                CurrentTitle: "",
                CurrentDate: "",
                SummaryText: ops["galnetIdleNoArticles"]);
        }

        int idx = Math.Clamp(_currentIndex, 0, articles.Count - 1);
        var art = articles[idx];
        string state = _isPlaying ? ops["galnetStatePlaying"] : (_isPaused ? ops["galnetStatePaused"] : ops["galnetStateReady"]);
        string summary = string.Create(
            CultureInfo.InvariantCulture,
            $"GalNet [{idx + 1}/{articles.Count}] ({state}): {art.Title}");

        return new GalnetPlayerSnapshot(
            IsPlaying: _isPlaying,
            IsPaused: _isPaused,
            CurrentIndex: idx,
            TotalArticles: articles.Count,
            CurrentTitle: art.Title,
            CurrentDate: art.DateDisplay,
            SummaryText: summary);
    }

    private void PublishSnapshot(GalnetPlayerSnapshot snap)
    {
        foreach (var h in Delegate.EnumerateInvocationList(SnapshotUpdated))
        {
            try { h(snap); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("GalnetPlayer", "Snapshot subscriber failed.", ex); }
        }
    }

    /// <summary>Unsubscribes cleanly from GalNet and speech events; safe against double-dispose.</summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _galnet.ArticlesUpdated -= OnArticlesUpdated;
        if (_alertSpeech is not null)
            _alertSpeech.SpeakingStateChanged -= OnAlertSpeakingStateChanged;

        bool wasPlaying;
        lock (_sync)
        {
            wasPlaying = _isPlaying;
            _isPlaying = false;
            _isPaused = false;
            Interlocked.Increment(ref _playbackGeneration);
        }

        if (wasPlaying)
            _alertSpeech?.StopSpeaking();
    }
}
