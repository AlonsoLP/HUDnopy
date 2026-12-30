// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/CommsHubService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Intercepts live player ReceiveText chat messages for opt-in AI
//              translation + optional TTS, and dispatches quick-reply presets.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Manages incoming player comms chat feed (filtering NPC traffic), opt-in AI translation,
/// optional voice narration, and one-tap / voice quick-reply messages.
/// </summary>
public sealed class CommsHubService : IDisposable
{
    private const int MaxMessages = 40;
    private const int MaxPresets = 32;

    private static readonly FrozenSet<string> PlayerChannels = new[]
    {
        "player", "local", "wing", "squadron", "squadleaders", "starsystem", "friend", "voicechat"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly string[] VoicePrefixes = ["send ", "chat ", "comms ", "enviar ", "mensaje "];
    private static readonly List<CommsQuickReplyPreset> DefaultPresets = CommsQuickReplyPreset.CreateDefaults();

    private sealed record CachedCommsSnapshot(
        long MsgVersion,
        long PresetsVersion,
        IReadOnlyList<CommsQuickReplyPreset>? CustomPresetsRef,
        int CustomPresetsCount,
        bool TranslatorEnabled,
        bool SpeakTranslations,
        string TargetLang,
        bool MaskTargetsAndCmdr,
        bool ShouldRedactBody,
        CommsHubSnapshot Snapshot);

    private readonly ConfigService _configService;
    private readonly GameEventHub _gameEvents;
    private readonly AiCopilotService _aiCopilot;
    private readonly InputSimulatorService _inputSimulator;
    private readonly AlertSpeechService? _alertSpeech;
    private readonly Func<ShipState>? _getState;
    private readonly Lock _syncLock = new();
    private readonly List<CommsChatMessage> _messages = new();
    private readonly List<Task> _pendingTranslations = new();
    private readonly SemaphoreSlim _translateGate = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private long _messagesVersion;
    private long _presetsVersion;
    private CachedCommsSnapshot? _cachedSnapshot;
    private int _disposed;

    /// <summary>Raised outside locks whenever chat feed, translations, settings, or presets update.</summary>
    public event Action? Changed;

    public CommsHubService(
        ConfigService configService,
        GameEventHub gameEvents,
        AiCopilotService aiCopilot,
        InputSimulatorService inputSimulator,
        AlertSpeechService? alertSpeech = null,
        Func<ShipState>? getState = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _aiCopilot = aiCopilot ?? throw new ArgumentNullException(nameof(aiCopilot));
        _inputSimulator = inputSimulator ?? throw new ArgumentNullException(nameof(inputSimulator));
        _alertSpeech = alertSpeech;
        _getState = getState;

        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    public CommsHubSnapshot GetSnapshot(bool maskTargetsAndCmdr = false, ShipState? rawState = null, bool maskBody = false)
    {
        bool translatorEnabled;
        bool speakTranslations;
        string targetLanguage;
        List<CommsQuickReplyPreset>? customPresetsRef;
        int customPresetsCount;
        StreamerPrivacySettings privacy;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            translatorEnabled = cfg.EnableCommsTranslator;
            speakTranslations = cfg.CommsTranslatorSpeakTts;
            targetLanguage = string.IsNullOrWhiteSpace(cfg.InterfaceLanguage) ? "en-GB" : cfg.InterfaceLanguage;
            customPresetsRef = cfg.CommsQuickReplies;
            customPresetsCount = customPresetsRef?.Count ?? 0;
            privacy = StreamerPrivacyService.CaptureSettings(cfg);
        }

        bool shouldRedactBody = (maskTargetsAndCmdr || maskBody) && privacy.Enabled &&
                                (privacy.HideLocation || privacy.HideCarrier || privacy.HideTargetsAndCmdr || privacy.HideCredits);
        long msgVer = Volatile.Read(ref _messagesVersion);
        long presetsVer = Volatile.Read(ref _presetsVersion);
        var cached = Volatile.Read(ref _cachedSnapshot);
        if (cached is not null &&
            cached.MsgVersion == msgVer &&
            cached.PresetsVersion == presetsVer &&
            ReferenceEquals(cached.CustomPresetsRef, customPresetsRef) &&
            cached.CustomPresetsCount == customPresetsCount &&
            cached.TranslatorEnabled == translatorEnabled &&
            cached.SpeakTranslations == speakTranslations &&
            cached.MaskTargetsAndCmdr == maskTargetsAndCmdr &&
            cached.ShouldRedactBody == shouldRedactBody &&
            string.Equals(cached.TargetLang, targetLanguage, StringComparison.Ordinal) &&
            (!shouldRedactBody || cached.Snapshot.Messages.Count == 0))
        {
            return cached.Snapshot;
        }

        List<CommsQuickReplyPreset> presets;
        lock (ConfigService.StateSyncRoot)
            presets = ResolvePresetsLocked(_configService.Current);

        ShipState? effectiveState = rawState ?? _getState?.Invoke();

        List<CommsChatMessage> msgs;
        long lockedMsgVer;
        lock (_syncLock)
        {
            lockedMsgVer = Volatile.Read(ref _messagesVersion);
            if (maskTargetsAndCmdr || shouldRedactBody)
            {
                msgs = new List<CommsChatMessage>(_messages.Count);
                foreach (var m in _messages)
                {
                    string orig = shouldRedactBody
                        ? StreamerPrivacyService.RedactFreeText(m.OriginalText, effectiveState, privacy, "obs")
                        : m.OriginalText;
                    string trans = shouldRedactBody && !string.IsNullOrEmpty(m.TranslatedText)
                        ? StreamerPrivacyService.RedactFreeText(m.TranslatedText, effectiveState, privacy, "obs")
                        : m.TranslatedText;
                    msgs.Add(m with
                    {
                        Sender = maskTargetsAndCmdr ? StreamerPrivacyService.RedactedTag : m.Sender,
                        OriginalText = orig,
                        TranslatedText = trans
                    });
                }
            }
            else
            {
                msgs = new List<CommsChatMessage>(_messages);
            }
        }

        int translatedCount = msgs.Count(static m => m.WasTranslated);
        var snap = new CommsHubSnapshot(
            translatorEnabled,
            speakTranslations,
            targetLanguage,
            msgs.Count,
            translatedCount,
            msgs,
            presets);

        if (!shouldRedactBody || msgs.Count == 0)
        {
            Volatile.Write(
                ref _cachedSnapshot,
                new CachedCommsSnapshot(
                    lockedMsgVer,
                    presetsVer,
                    customPresetsRef,
                    customPresetsCount,
                    translatorEnabled,
                    speakTranslations,
                    targetLanguage,
                    maskTargetsAndCmdr,
                    shouldRedactBody,
                    snap));
        }
        return snap;
    }

    private static List<CommsQuickReplyPreset> ResolvePresetsLocked(AppConfig cfg) =>
        cfg.CommsQuickReplies is { Count: > 0 } list
            ? list.Where(static p => p is not null).ToList()
            : DefaultPresets;

    public CommsHubSnapshot UpdateSettings(bool? translatorEnabled = null, bool? speakTranslations = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return GetSnapshot();

        bool changed = false;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            if (translatorEnabled is bool t && cfg.EnableCommsTranslator != t)
            {
                cfg.EnableCommsTranslator = t;
                changed = true;
            }
            if (speakTranslations is bool s && cfg.CommsTranslatorSpeakTts != s)
            {
                cfg.CommsTranslatorSpeakTts = s;
                changed = true;
            }
        }
        if (changed)
        {
            _configService.Save();
            PublishChanged();
        }
        return GetSnapshot();
    }

    public CommsHubSnapshot SaveQuickReplyPreset(string? id, string label, string channel, string message, string? voiceTrigger = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return GetSnapshot();

        string cleanMsg = InputSimulatorService.SanitizeCommsMessage(message);
        if (string.IsNullOrWhiteSpace(cleanMsg))
            return GetSnapshot();

        string cleanLabel = string.IsNullOrWhiteSpace(label)
            ? JournalEventHelpers.TruncateSafe(cleanMsg, 20)
            : JournalEventHelpers.TruncateSafe(label, 40);
        string normChannel = InputSimulatorService.NormalizeCommsChannel(channel);
        if (string.IsNullOrEmpty(normChannel))
            normChannel = "/l";
        string cleanTrigger = JournalEventHelpers.TruncateSafe((voiceTrigger ?? cleanLabel).ToLowerInvariant(), 48);
        string presetId = string.IsNullOrWhiteSpace(id) ? Guid.NewGuid().ToString("N")[..10] : id.Trim();
        var preset = new CommsQuickReplyPreset(presetId, cleanLabel, normChannel, cleanMsg, cleanTrigger);

        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            cfg.CommsQuickReplies ??= CommsQuickReplyPreset.CreateDefaults();
            cfg.CommsQuickReplies.RemoveAll(static p => p is null);
            int existing = cfg.CommsQuickReplies.FindIndex(p => string.Equals(p.Id, presetId, StringComparison.OrdinalIgnoreCase));
            if (existing >= 0)
                cfg.CommsQuickReplies[existing] = preset;
            else if (cfg.CommsQuickReplies.Count < MaxPresets)
                cfg.CommsQuickReplies.Add(preset);
            else
                return GetSnapshot();
            Interlocked.Increment(ref _presetsVersion);
        }
        _configService.Save();
        PublishChanged();
        return GetSnapshot();
    }

    public CommsHubSnapshot DeleteQuickReplyPreset(string? id)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(id))
            return GetSnapshot();
        bool removed;
        lock (ConfigService.StateSyncRoot)
        {
            var list = _configService.Current.CommsQuickReplies;
            removed = list is not null && list.RemoveAll(p => p is null || string.Equals(p.Id, id.Trim(), StringComparison.OrdinalIgnoreCase)) > 0;
            if (removed)
                Interlocked.Increment(ref _presetsVersion);
        }
        if (removed)
        {
            _configService.Save();
            PublishChanged();
        }
        return GetSnapshot();
    }

    public void ClearMessages()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_syncLock)
        {
            _messages.Clear();
            Interlocked.Increment(ref _messagesVersion);
        }
        PublishChanged();
    }

    public async Task<(bool Ok, string Status)> SendQuickReplyByIdAsync(string? presetId, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "CommsHub service disposed.");
        if (string.IsNullOrWhiteSpace(presetId))
            return (false, SettingsLoc("commsMissingPresetIdMsg"));

        CommsQuickReplyPreset? found;
        lock (ConfigService.StateSyncRoot)
        {
            found = ResolvePresetsLocked(_configService.Current)
                .FirstOrDefault(p => string.Equals(p.Id, presetId.Trim(), StringComparison.OrdinalIgnoreCase));
        }
        if (found is null)
            return (false, SettingsLocFmt("commsPresetNotFoundFmt", presetId));

        return await _inputSimulator.SendCommsChatAsync(found.Channel, found.Message, ct).ConfigureAwait(false);
    }

    private string SettingsLoc(string key)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return SettingsTranslations.ForLanguage(lang)[key];
    }

    private string SettingsLocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, SettingsLoc(key), args);

    public Task<(bool Ok, string Status)> SendCustomChatAsync(string? channel, string message, CancellationToken ct = default) =>
        Volatile.Read(ref _disposed) != 0
            ? Task.FromResult((false, "CommsHub service disposed."))
            : _inputSimulator.SendCommsChatAsync(channel, message, ct);

    public async Task<(bool Matched, string Reply)> TryHandleVoiceQuickReplyAsync(string normalizedPrompt, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(normalizedPrompt))
            return (false, "");

        string q = normalizedPrompt.Trim();
        foreach (string prefix in VoicePrefixes)
        {
            if (q.StartsWith(prefix, StringComparison.Ordinal))
            {
                q = q[prefix.Length..].Trim();
                break;
            }
        }
        if (q.Length == 0)
            return (false, "");

        CommsQuickReplyPreset? matched;
        string lang;
        lock (ConfigService.StateSyncRoot)
        {
            lang = _configService.Current.InterfaceLanguage;
            var presets = ResolvePresetsLocked(_configService.Current);
            matched = presets.FirstOrDefault(p =>
                (!string.IsNullOrWhiteSpace(p.VoiceTrigger) && string.Equals(p.VoiceTrigger.Trim(), q, StringComparison.OrdinalIgnoreCase)) ||
                string.Equals(p.Id, q, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(p.Label, q, StringComparison.OrdinalIgnoreCase));
        }

        if (matched is null)
            return (false, "");

        var (ok, status) = await _inputSimulator.SendCommsChatAsync(matched.Channel, matched.Message, ct).ConfigureAwait(false);
        var ops = OperationsTranslations.ForLanguage(lang);
        if (ok)
        {
            string sentTpl = ops.TryGetValue("commsSentToast", out var sLbl) ? sLbl : "Comms sent: {0}";
            return (true, sentTpl.Contains("{0}", StringComparison.Ordinal) ? string.Format(System.Globalization.CultureInfo.InvariantCulture, sentTpl, status) : $"{sentTpl} ({status})");
        }
        return (true, status);
    }

    internal async Task WaitForPendingTranslationsAsync(TimeSpan timeout)
    {
        Task[] snapshot;
        lock (_syncLock)
            snapshot = _pendingTranslations.Where(static t => !t.IsCompleted).ToArray();
        if (snapshot.Length == 0)
            return;
        using var delayCts = new CancellationTokenSource(timeout);
        try
        {
            await Task.WhenAny(Task.WhenAll(snapshot), Task.Delay(timeout, delayCts.Token)).ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsHistorical || ev.IsReplay)
            return;
        if (!string.Equals(ev.EventType, "ReceiveText", StringComparison.OrdinalIgnoreCase))
            return;

        string channel = JsonElementExtensions.GetStr(ev.Data, "Channel")?.Trim() ?? "";
        if (!PlayerChannels.Contains(channel))
            return;

        string rawFrom = JsonElementExtensions.GetStr(ev.Data, "From") ?? "";
        string from = (JsonElementExtensions.GetStr(ev.Data, "From_Localised") ?? rawFrom).Trim();
        string rawMsg = JsonElementExtensions.GetStr(ev.Data, "Message") ?? "";
        string message = (JsonElementExtensions.GetStr(ev.Data, "Message_Localised") ?? rawMsg).Trim();

        if (string.IsNullOrWhiteSpace(from) ||
            from.StartsWith("$", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(message) ||
            rawMsg.StartsWith("$", StringComparison.Ordinal))
        {
            return;
        }

        var ts = ev.Timestamp == default ? DateTimeOffset.UtcNow : ev.Timestamp.ToUniversalTime();
        string tsDisplay = ts.ToLocalTime().ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        string id = Guid.NewGuid().ToString("N")[..12];

        bool translateActive;
        string targetLang;
        var (hideLoc, _, hideTargetsAndCmdr, _) = CommunitySyncHelpers.CaptureGlobalPrivacyFlags(_configService);
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            translateActive = cfg.EnableCommsTranslator && cfg.EnableAiCopilot && !hideLoc && !hideTargetsAndCmdr;
            targetLang = string.IsNullOrWhiteSpace(cfg.InterfaceLanguage) ? "en-GB" : cfg.InterfaceLanguage;
        }

        lock (_syncLock)
        {
            // Deduplicate identical message within 5s
            if (_messages.Any(m =>
                    string.Equals(m.Sender, from, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(m.OriginalText, message, StringComparison.Ordinal) &&
                    Math.Abs((ts - m.TimestampUtc).TotalSeconds) <= 5.0))
            {
                return;
            }

            _messages.Insert(0, new CommsChatMessage(
                id,
                ts,
                tsDisplay,
                channel,
                from,
                message,
                "",
                false,
                targetLang));
            if (_messages.Count > MaxMessages)
                _messages.RemoveRange(MaxMessages, _messages.Count - MaxMessages);
            Interlocked.Increment(ref _messagesVersion);
        }

        PublishChanged();

        if (translateActive && Volatile.Read(ref _disposed) == 0)
        {
            try
            {
                if (!_disposeCts.IsCancellationRequested)
                {
                    var task = TranslateInBackgroundAsync(id, from, message, targetLang, _disposeCts.Token);
                    lock (_syncLock)
                    {
                        _pendingTranslations.RemoveAll(static t => t.IsCompleted);
                        _pendingTranslations.Add(task);
                    }
                }
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    private async Task TranslateInBackgroundAsync(
        string messageId,
        string sender,
        string originalText,
        string targetLang,
        CancellationToken ct)
    {
        bool gateAcquired = false;
        try
        {
            await _translateGate.WaitAsync(ct).ConfigureAwait(false);
            gateAcquired = true;
            if (Volatile.Read(ref _disposed) != 0)
                return;

            var (ok, translated) = await _aiCopilot.TranslateCommsTextAsync(originalText, targetLang, ct).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) != 0 ||
                !ok || string.IsNullOrWhiteSpace(translated) ||
                string.Equals(translated.Trim(), originalText.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            bool updated = false;
            lock (_syncLock)
            {
                int idx = _messages.FindIndex(m => string.Equals(m.Id, messageId, StringComparison.Ordinal));
                if (idx >= 0)
                {
                    _messages[idx] = _messages[idx] with
                    {
                        TranslatedText = translated,
                        WasTranslated = true,
                        TargetLanguage = targetLang
                    };
                    Interlocked.Increment(ref _messagesVersion);
                    updated = true;
                }
            }

            if (updated && Volatile.Read(ref _disposed) == 0)
            {
                PublishChanged();
                bool speak;
                StreamerPrivacySettings privacy;
                lock (ConfigService.StateSyncRoot)
                {
                    speak = _configService.Current.CommsTranslatorSpeakTts;
                    privacy = StreamerPrivacyService.CaptureSettings(_configService.Current);
                }
                if (speak && _alertSpeech is not null)
                {
                    bool redactTts = StreamerPrivacyService.ShouldRedact(privacy, "tts");
                    string spokenSender = redactTts && privacy.HideTargetsAndCmdr ? "Commander" : sender;
                    string spokenBody = redactTts
                        ? StreamerPrivacyService.RedactFreeText(translated, _getState?.Invoke(), privacy, "tts")
                        : translated;
                    _alertSpeech.SpeakCustomText($"{spokenSender}: {spokenBody}");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("CommsHub", $"Background translation failed: {ex.Message}");
        }
        finally
        {
            if (gateAcquired)
            {
                try { _translateGate.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    /// <summary>
    /// Clears recent incoming chat messages when switching active commander profile.
    /// </summary>
    public void ResetForCommanderSwitch()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        lock (_syncLock)
        {
            _messages.Clear();
            Interlocked.Increment(ref _messagesVersion);
        }
        PublishChanged();
    }

    private void PublishChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        foreach (var handler in Delegate.EnumerateInvocationList(Changed))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("CommsHub", $"Changed subscriber failed: {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        try { _disposeCts.Cancel(); } catch { }
        // Do not dispose _translateGate or _disposeCts concurrently while background translation tasks may still reference them.
    }
}
