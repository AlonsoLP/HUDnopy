// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/WebServer/WebServerService.Endpoints.Hardware.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Prometheus /metrics and Hardware / OpenDeck API endpoints.
//              /metrics, /api/hardware/catalog, and /api/hardware/action are
//              strictly loopback-only; /api/hardware/state and icon/{key}
//              match /ws/hardware access rules (LAN allowed when enabled).
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

public partial class WebServerService
{
    private readonly Lock _radioVolumeSaveLock = new();
    private System.Threading.Timer? _radioVolumeSaveTimer;
    private bool _radioVolumeSavePending;

    private void ScheduleRadioVolumeConfigSave()
    {
        lock (_radioVolumeSaveLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            _radioVolumeSavePending = true;
            if (_radioVolumeSaveTimer is null)
            {
                _radioVolumeSaveTimer = new System.Threading.Timer(_ => AppDiagnosticsLogger.RunSafeTimerCallback("WebServer.Hardware", "FlushRadioVolumeConfigSave", FlushRadioVolumeConfigSave), null, 500, Timeout.Infinite);
            }
            else
            {
                _radioVolumeSaveTimer.Change(500, Timeout.Infinite);
            }
        }
    }

    private void FlushRadioVolumeConfigSave()
    {
        bool shouldSave;
        lock (_radioVolumeSaveLock)
        {
            shouldSave = _radioVolumeSavePending;
            _radioVolumeSavePending = false;
        }
        if (shouldSave)
            _configService.Save();
    }

    private void DisposeRadioVolumeSaveTimer()
    {
        System.Threading.Timer? timer;
        bool shouldFlush;
        lock (_radioVolumeSaveLock)
        {
            timer = _radioVolumeSaveTimer;
            _radioVolumeSaveTimer = null;
            shouldFlush = _radioVolumeSavePending;
            _radioVolumeSavePending = false;
        }
        timer?.Dispose();
        if (shouldFlush)
            _configService.Save();
    }

    /// <summary>
    /// Number of currently connected <c>/ws/hardware</c> bridge clients.
    /// </summary>
    public int ConnectedHardwareClientCount => _hardwareSockets.Count;

    /// <summary>
    /// Closes and removes all connected <c>/ws/hardware</c> clients (e.g. when Hardware API is disabled).
    /// </summary>
    public void CloseHardwareSockets()
    {
        Volatile.Write(ref _lastHardwareBroadcastBytes, null);
        if (_hardwareSockets.IsEmpty)
            return;
        bool removedAny = false;
        foreach (var (id, _) in _hardwareSockets)
        {
            if (_hardwareSockets.TryRemove(id, out var removed))
            {
                removedAny = true;
                _ = CloseClientSafelyAsync(removed, WebSocketCloseStatus.NormalClosure, "Hardware API disabled");
            }
        }
        if (removedAny)
            RaiseServerStatusChanged();
    }

    private sealed record SarPodsCache(List<CargoItem>? CargoRef, int ItemCount, int CargoUsed, int SarTons);
    private SarPodsCache? _sarPodsCache;

    private readonly Lock _discoveryMemoLock = new();
    private (int Port, string CertFp, bool ApiEnabled, bool ActionsEnabled)? _lastDiscoveryWritten;
    private readonly Lock _radioVolumeDeltaLock = new();

    /// <summary>
    /// Writes the non-secret <c>hardware-bridge.json</c> discovery file beside <c>config.json</c>
    /// so the OpenDeck bridge tracks port changes, toggles, and certificate rotations live.
    /// </summary>
    public void SyncHardwareDiscoveryFile()
    {
        int port;
        bool apiEnabled;
        bool actionsEnabled;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            port = IsRunning && CurrentPort > 0 ? CurrentPort : cfg.WebServerPort;
            apiEnabled = cfg.EnableHardwareApi;
            actionsEnabled = apiEnabled && cfg.EnableHardwareActions;
        }

        string discPath = OpenDeckPluginPackager.ResolveDiscoveryFilePath(_configService.ConfigFilePath);
        if (!apiEnabled && !System.IO.File.Exists(discPath))
        {
            lock (_discoveryMemoLock)
                _lastDiscoveryWritten = null;
            return;
        }

        string? certFp = CertificateFingerprint;
        if (string.IsNullOrWhiteSpace(certFp))
        {
            // Fast-path check before decrypting web-certificate.dat when server is stopped.
            lock (_discoveryMemoLock)
            {
                if (_lastDiscoveryWritten is { } prev &&
                    prev.Port == port &&
                    prev.ApiEnabled == apiEnabled &&
                    prev.ActionsEnabled == actionsEnabled &&
                    System.IO.File.Exists(discPath))
                {
                    return;
                }
            }
            using var existingCert = WebHttpsCertificate.TryLoadExistingWithoutRegenerating();
            certFp = existingCert?.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256);
        }

        string normalizedFp = certFp ?? "";
        var nextKey = (port, normalizedFp, apiEnabled, actionsEnabled);
        lock (_discoveryMemoLock)
        {
            if (_lastDiscoveryWritten == nextKey && System.IO.File.Exists(discPath))
                return;
        }

        var info = new HardwareDiscoveryInfo(
            Port: port,
            CertSha256: normalizedFp,
            HardwareApiEnabled: apiEnabled,
            HardwareActionsEnabled: actionsEnabled,
            UpdatedUtc: DateTimeOffset.UtcNow.ToString("O"));
        if (OpenDeckPluginPackager.WriteDiscoveryFile(_configService.ConfigFilePath, info))
        {
            lock (_discoveryMemoLock)
                _lastDiscoveryWritten = nextKey;
        }
    }

    internal HardwareLiveContext BuildHardwareLiveContextSnapshot(ShipState state) => BuildHardwareLiveContext(state);

    private HardwareLiveContext BuildHardwareLiveContext(ShipState state)
    {
        bool radioPlaying = false;
        int radioVolume = 80;
        string radioStationName = "";
        if (CockpitRadio is { } radio)
        {
            try
            {
                var rs = radio.GetStatus();
                radioPlaying = rs.IsPlaying;
                radioVolume = rs.VolumePercent;
                radioStationName = rs.StationName ?? "";
            }
            catch { }
        }

        int masterVolume = 100;
        bool masterMuted = false;
        int voiceVolume = 100;
        bool voiceMuted = false;
        bool enableAiCopilot = false;
        bool nightMode = false;
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            masterVolume = cfg.AudioMasterVolumePercent;
            masterMuted = cfg.AudioMasterMuted;
            voiceVolume = cfg.AudioVoiceVolumePercent;
            voiceMuted = cfg.AudioVoiceMuted;
            enableAiCopilot = cfg.EnableAiCopilot;
            nightMode = NightModeEvaluator.Evaluate(cfg).IsActiveNow;
        }

        var (_, _, hideLocation, _, _, hideCredits, _) = GetWebPrivacyFlags();

        string routeNextSystem = "";
        int routeRemaining = 0;
        if (RouteFeeder is { } rf)
        {
            try
            {
                var rfSnap = rf.Current;
                routeRemaining = Math.Max(0, rfSnap.RemainingCount);
                routeNextSystem = hideLocation
                    ? (routeRemaining > 0 ? StreamerPrivacyService.RedactedTag : "")
                    : (rfSnap.NextSystemName ?? "");
            }
            catch { }
        }

        int sarPods = 0;
        try
        {
            var cargoRef = state.CargoInventory;
            int cargoCount = cargoRef?.Count ?? 0;
            var cached = Volatile.Read(ref _sarPodsCache);
            if (cached is not null &&
                ReferenceEquals(cached.CargoRef, cargoRef) &&
                cached.ItemCount == cargoCount &&
                cached.CargoUsed == state.CargoUsed)
            {
                sarPods = cached.SarTons;
            }
            else
            {
                sarPods = SearchAndRescueService.AnalyzeCargo(state).TotalSarTons;
                Volatile.Write(ref _sarPodsCache, new SarPodsCache(cargoRef, cargoCount, state.CargoUsed, sarPods));
            }
        }
        catch { }

        bool canopyBreached = state.LowOxygen;
        int canopyOxygenSec = 0;
        if (CanopyBreach is { } cb)
        {
            try
            {
                var cbSnap = cb.Current;
                canopyBreached = cbSnap.Active || state.LowOxygen;
                canopyOxygenSec = Math.Max(0, cbSnap.RemainingSeconds);
            }
            catch { }
        }

        string covasState = !enableAiCopilot
            ? "off"
            : (_alertSpeech?.IsSpeaking == true ? "speaking" : (_aiCopilot.IsThinking ? "thinking" : "ready"));

        string rebuyRisk = "unknown";
        int rebuyCount = -1;
        if (hideCredits)
        {
            rebuyRisk = "hidden";
        }
        else if (RebuyAudit is { } ra)
        {
            try
            {
                var raSnap = ra.Current;
                rebuyRisk = string.IsNullOrWhiteSpace(raSnap.RiskLevel) ? "unknown" : raSnap.RiskLevel;
                rebuyCount = raSnap.RebuyCost > 0 && double.IsFinite(raSnap.CoverageRatio)
                    ? Math.Clamp((int)Math.Floor(raSnap.CoverageRatio), 0, 999)
                    : -1;
            }
            catch { }
        }
        else if (state.ShipRebuyCost > 0)
        {
            double ratio = state.Credits / (double)state.ShipRebuyCost;
            rebuyCount = double.IsFinite(ratio) ? Math.Clamp((int)Math.Floor(ratio), 0, 999) : -1;
            rebuyRisk = ratio >= 2.0 ? "safe" : (ratio >= 1.0 ? "warning" : "critical");
        }

        var (alertsCount, _, warningCount, criticalCount) = _alertService.GetActiveBannerSeverityCounts();
        string highestSeverity = alertsCount == 0
            ? "none"
            : (criticalCount > 0 ? "critical" : (warningCount > 0 ? "warning" : "information"));

        return new HardwareLiveContext(
            RadioPlaying: radioPlaying,
            RadioVolume: radioVolume,
            SarPodsCount: sarPods,
            ActiveAlertsCount: alertsCount,
            HighestAlertSeverity: highestSeverity,
            MasterVolume: masterVolume,
            MasterMuted: masterMuted,
            VoiceVolume: voiceVolume,
            VoiceMuted: voiceMuted,
            RadioStationName: radioStationName,
            RouteNextSystem: routeNextSystem,
            RouteRemaining: routeRemaining,
            CanopyBreached: canopyBreached,
            CanopyOxygenSec: canopyOxygenSec,
            CovasState: covasState,
            RebuyRisk: rebuyRisk,
            RebuyCount: rebuyCount,
            NightMode: nightMode);
    }

    private async Task<(bool Success, string Message)> ExecutePipPresetSequenceAsync(string preset, CancellationToken ct)
    {
        if (!await _pipPresetLock.WaitAsync(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false))
            return (false, SettingsTranslations.ForLanguage(GetConfigInterfaceLanguage())["hardwarePipSequenceBusyMsg"]);

        try
        {
            IReadOnlyList<string> seq = PipAdvisorEngine.GetPresetSequence(preset);
            bool ok = true;
            string lastMsg = "";
            foreach (string step in seq)
            {
                var (stepOk, msg) = await _inputSimulator.ExecuteActionAsync(step, ct).ConfigureAwait(false);
                lastMsg = msg;
                if (!stepOk)
                {
                    ok = false;
                    break;
                }
                await Task.Delay(55, ct).ConfigureAwait(false);
            }
            return (ok, ok ? preset : lastMsg);
        }
        finally
        {
            _pipPresetLock.Release();
        }
    }

    private async Task<HardwareActionResult> ExecuteHardwareActionAsync(HardwareActionRequest request, CancellationToken ct)
    {
        string type = (request.Type ?? "").Trim().ToLowerInvariant();
        string id = (request.Id ?? "").Trim();

        HardwareActionResult result;
        switch (type)
        {
            case "bind":
                if (string.IsNullOrWhiteSpace(id))
                    return new HardwareActionResult(false, "Missing action id.");
                if (CockpitRadio is { } bindRadio)
                {
                    var radioRes = await bindRadio.TryHandleDeckActionAsync(id).ConfigureAwait(false);
                    if (radioRes.Handled)
                    {
                        result = new HardwareActionResult(radioRes.Success, radioRes.Message);
                        break;
                    }
                }
                var (bindOk, bindMsg) = await _inputSimulator.ExecuteActionAsync(id, ct).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(bindMsg))
                    SetStatusBarMessage(bindOk ? $"✓ {bindMsg}" : $"⚠ {bindMsg}", notifyDesktop: true);
                result = new HardwareActionResult(bindOk, bindMsg);
                break;

            case "pip_preset":
                string preset = string.IsNullOrWhiteSpace(id) ? "balanced" : id.ToLowerInvariant();
                var (pipOk, pipMsg) = await ExecutePipPresetSequenceAsync(preset, ct).ConfigureAwait(false);
                result = new HardwareActionResult(pipOk, pipMsg);
                break;

            case "radio_toggle":
                if (CockpitRadio is not { } toggleRadio)
                    return new HardwareActionResult(false, "Cockpit Radio unavailable.");
                var toggleStatus = toggleRadio.GetStatus();
                if (toggleStatus.IsPlaying || toggleStatus.SignalState is "connecting" or "reconnecting")
                {
                    toggleRadio.Stop();
                    result = new HardwareActionResult(true, "Radio stopped.");
                }
                else
                {
                    var playTask = toggleRadio.PlayAsync(string.IsNullOrWhiteSpace(id) ? null : id);
                    using var delayCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var done = await Task.WhenAny(playTask, Task.Delay(1800, delayCts.Token)).ConfigureAwait(false);
                    if (done == playTask)
                    {
                        delayCts.Cancel();
                        var (playOk, playMsg) = await playTask.ConfigureAwait(false);
                        result = new HardwareActionResult(playOk, playMsg);
                    }
                    else
                    {
                        _ = playTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        result = new HardwareActionResult(true, "Tuning radio...");
                    }
                }
                break;

            case "radio_station":
                if (CockpitRadio is not { } stationRadio)
                    return new HardwareActionResult(false, "Cockpit Radio unavailable.");
                if (string.IsNullOrWhiteSpace(id))
                    return new HardwareActionResult(false, "Missing radio station id.");
                if (!stationRadio.GetAllStations().Any(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase)))
                    return new HardwareActionResult(false, $"Unknown radio station '{id}'.");
                var stTask = stationRadio.PlayAsync(id);
                using (var stDelayCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var stDone = await Task.WhenAny(stTask, Task.Delay(1800, stDelayCts.Token)).ConfigureAwait(false);
                    if (stDone == stTask)
                    {
                        stDelayCts.Cancel();
                        var (stOk, stMsg) = await stTask.ConfigureAwait(false);
                        result = new HardwareActionResult(stOk, stMsg);
                    }
                    else
                    {
                        _ = stTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        result = new HardwareActionResult(true, $"Tuning {id}...");
                    }
                }
                break;

            case "radio_volume":
                if (CockpitRadio is not { } volRadio)
                    return new HardwareActionResult(false, "Cockpit Radio unavailable.");
                int targetVol;
                lock (_radioVolumeDeltaLock)
                {
                    if (request.Value.HasValue)
                        targetVol = Math.Clamp(request.Value.Value, 0, 100);
                    else if (request.Delta.HasValue)
                        targetVol = Math.Clamp(volRadio.GetStatus().VolumePercent + Math.Clamp(request.Delta.Value, -50, 50), 0, 100);
                    else
                        return new HardwareActionResult(false, "Missing 'delta' or 'value' for radio_volume.");
                    volRadio.SetVolumePercent(targetVol);
                }
                ScheduleRadioVolumeConfigSave();
                result = new HardwareActionResult(true, $"Volume {targetVol}%");
                break;

            case "alerts_dismiss":
                int dismissed = string.IsNullOrWhiteSpace(id)
                    ? _alertService.DismissAllActiveAlerts()
                    : (_alertService.DismissActiveAlert(id) ? 1 : 0);
                result = new HardwareActionResult(true, $"Dismissed {dismissed} alert(s).");
                break;

            case "macro_cancel":
                bool cancelled = _inputSimulator.CancelActiveMacro();
                result = new HardwareActionResult(true, cancelled ? "Active macro cancelled." : "No active macro.");
                break;

            case "tts_stop":
                GalnetPlayer?.Stop();
                _alertSpeech?.StopSpeaking();
                result = new HardwareActionResult(true, "Speech stopped.");
                break;

            case "route_copy_next":
                if (RouteFeeder is not { } copyRf)
                    return new HardwareActionResult(false, "Route Feeder unavailable.");
                var (copied, copiedSys) = copyRf.RequestCopyCurrent();
                var (_, _, hideLocCopy, _, _, _, _) = GetWebPrivacyFlags();
                result = copied
                    ? new HardwareActionResult(true, hideLocCopy ? "Copied next waypoint." : $"Copied {copiedSys}")
                    : new HardwareActionResult(false, "No active route.");
                break;

            case "route_step":
                if (RouteFeeder is not { } stepRf)
                    return new HardwareActionResult(false, "Route Feeder unavailable.");
                if (stepRf.Current.TotalCount == 0)
                    return new HardwareActionResult(false, "No active route.");
                bool goPrev = request.Delta.HasValue
                    ? request.Delta.Value < 0
                    : id.Equals("prev", StringComparison.OrdinalIgnoreCase) || id.Equals("previous", StringComparison.OrdinalIgnoreCase);
                var stepSnap = goPrev ? stepRf.StepPrevious() : stepRf.StepNext();
                var (_, _, hideLocStep, _, _, _, _) = GetWebPrivacyFlags();
                string stepMsg = hideLocStep
                    ? $"Route {stepSnap.CompletedCount}/{stepSnap.TotalCount}"
                    : (string.IsNullOrWhiteSpace(stepSnap.NextSystemName) ? "Route complete." : $"Next: {stepSnap.NextSystemName}");
                result = new HardwareActionResult(true, stepMsg);
                break;

            case "comms_preset":
                if (CommsHub is not { } comms)
                    return new HardwareActionResult(false, "Comms Hub unavailable.");
                if (string.IsNullOrWhiteSpace(id))
                    return new HardwareActionResult(false, "Missing comms preset id.");
                var (commsOk, commsStatus) = await comms.SendQuickReplyByIdAsync(id, ct).ConfigureAwait(false);
                result = new HardwareActionResult(commsOk, commsStatus);
                break;

            case "covas_quick":
                bool aiEnabled;
                lock (ConfigService.StateSyncRoot)
                    aiEnabled = _configService.Current.EnableAiCopilot;
                if (!aiEnabled)
                    return new HardwareActionResult(false, "COVAS AI Copilot is disabled in Settings.");
                string covasMode = string.IsNullOrWhiteSpace(id) ? "status" : id.ToLowerInvariant();
                if (covasMode == "clear")
                {
                    _aiCopilot.ClearHistory();
                    result = new HardwareActionResult(true, "COVAS history cleared.");
                    break;
                }
                Task<(bool Success, string Reply)> covasTask = covasMode switch
                {
                    "preflight" => _aiCopilot.RunPreFlightCheckAsync(streamToUi: false, externalCt: CancellationToken.None),
                    "galnet" => _aiCopilot.SummarizeGalnetAsync(streamToUi: false, externalCt: CancellationToken.None),
                    "session" => _aiCopilot.SummarizeSessionAsync(streamToUi: false, externalCt: CancellationToken.None),
                    _ => _aiCopilot.AskAsync(
                        OperationsTranslations.ForLanguage(GetConfigInterfaceLanguage())["aiQuickStatusPrompt"],
                        streamToUi: false,
                        externalCt: CancellationToken.None)
                };
                using (var covasDelayCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var covasDone = await Task.WhenAny(covasTask, Task.Delay(2500, covasDelayCts.Token)).ConfigureAwait(false);
                    if (covasDone == covasTask)
                    {
                        covasDelayCts.Cancel();
                        var (aiOk, aiReply) = await covasTask.ConfigureAwait(false);
                        result = new HardwareActionResult(aiOk, aiReply);
                    }
                    else
                    {
                        _ = covasTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        result = new HardwareActionResult(true, "COVAS processing...");
                    }
                }
                break;

            case "flight_recorder_toggle":
                if (_flightRecorder is null)
                    return new HardwareActionResult(false, "Flight recorder unavailable.");
                var (_, _, hideLocRec, _, _, _, _) = GetWebPrivacyFlags();
                var recCur = _flightRecorder.GetStatus();
                if (recCur.IsRecording)
                {
                    var (stopped, path, frames) = _flightRecorder.StopRecording();
                    string fileLabel = hideLocRec ? StreamerPrivacyService.RedactedTag : Path.GetFileName(path);
                    result = new HardwareActionResult(stopped, stopped ? $"Saved {fileLabel} ({frames} frames)." : "Not recording.");
                }
                else
                {
                    var (started, startMsg, startedPath) = _flightRecorder.StartRecording();
                    if (hideLocRec && !string.IsNullOrWhiteSpace(startedPath))
                    {
                        string startedFile = Path.GetFileName(startedPath);
                        if (!string.IsNullOrWhiteSpace(startedFile))
                            startMsg = startMsg.Replace(startedFile, StreamerPrivacyService.RedactedTag, StringComparison.OrdinalIgnoreCase);
                    }
                    result = new HardwareActionResult(started, startMsg);
                }
                break;

            case "checklist_reset":
                if (FlightChecklist is null)
                    return new HardwareActionResult(false, "Flight checklist unavailable.");
                FlightChecklist.ResetChecks();
                result = new HardwareActionResult(true, "Checklist reset.");
                break;

            case "audio_volume":
                string volChannel = string.IsNullOrWhiteSpace(id) ? "master" : id.ToLowerInvariant();
                if (volChannel is not ("master" or "voice"))
                    return new HardwareActionResult(false, $"Unsupported audio channel '{volChannel}'.");
                if (!request.Value.HasValue && !request.Delta.HasValue)
                    return new HardwareActionResult(false, "Missing 'delta' or 'value' for audio_volume.");
                int targetAudioVol;
                lock (ConfigService.StateSyncRoot)
                {
                    var cfg = _configService.Current;
                    int current = volChannel == "voice" ? cfg.AudioVoiceVolumePercent : cfg.AudioMasterVolumePercent;
                    targetAudioVol = request.Value.HasValue
                        ? Math.Clamp(request.Value.Value, 0, 100)
                        : Math.Clamp(current + Math.Clamp(request.Delta!.Value, -50, 50), 0, 100);
                    if (volChannel == "voice")
                        cfg.AudioVoiceVolumePercent = targetAudioVol;
                    else
                        cfg.AudioMasterVolumePercent = targetAudioVol;
                }
                CockpitRadio?.RefreshMixerGain();
                ScheduleRadioVolumeConfigSave();
                result = new HardwareActionResult(true, $"{(volChannel == "voice" ? "Voice" : "Master")} {targetAudioVol}%");
                break;

            case "audio_mute_toggle":
                string muteChannel = string.IsNullOrWhiteSpace(id) ? "master" : id.ToLowerInvariant();
                if (muteChannel is not ("master" or "voice"))
                    return new HardwareActionResult(false, $"Unsupported audio channel '{muteChannel}'.");
                bool isNowMuted;
                lock (ConfigService.StateSyncRoot)
                {
                    var cfg = _configService.Current;
                    if (muteChannel == "voice")
                    {
                        cfg.AudioVoiceMuted = !cfg.AudioVoiceMuted;
                        isNowMuted = cfg.AudioVoiceMuted;
                    }
                    else
                    {
                        cfg.AudioMasterMuted = !cfg.AudioMasterMuted;
                        isNowMuted = cfg.AudioMasterMuted;
                    }
                }
                CockpitRadio?.RefreshMixerGain();
                ScheduleRadioVolumeConfigSave();
                result = new HardwareActionResult(true, $"{(muteChannel == "voice" ? "Voice" : "Master")} {(isNowMuted ? "muted" : "unmuted")}.");
                break;

            case "radio_station_step":
                if (CockpitRadio is not { } stepRadio)
                    return new HardwareActionResult(false, "Cockpit Radio unavailable.");
                bool stepPrev = request.Delta.HasValue
                    ? request.Delta.Value < 0
                    : id.Equals("prev", StringComparison.OrdinalIgnoreCase) || id.Equals("previous", StringComparison.OrdinalIgnoreCase);
                var stepRadioTask = stepPrev ? stepRadio.PlayPreviousAsync() : stepRadio.PlayNextAsync();
                using (var stepDelayCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    var stepDone = await Task.WhenAny(stepRadioTask, Task.Delay(1800, stepDelayCts.Token)).ConfigureAwait(false);
                    if (stepDone == stepRadioTask)
                    {
                        stepDelayCts.Cancel();
                        var (srOk, srMsg) = await stepRadioTask.ConfigureAwait(false);
                        result = new HardwareActionResult(srOk, srMsg);
                    }
                    else
                    {
                        _ = stepRadioTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                        result = new HardwareActionResult(true, "Tuning radio...");
                    }
                }
                break;

            default:
                return new HardwareActionResult(false, $"Unsupported hardware action type '{type}'.");
        }

        OnBroadcastRequested();
        return result;
    }

    private HardwareCatalogResponse BuildHardwareCatalog(bool privacyActive, bool actionsEnabled)
    {
        string language;
        List<HardwareCatalogItem> macros;
        var customMacroIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (ConfigService.StateSyncRoot)
        {
            language = _configService.Current.InterfaceLanguage;
            var rawMacros = _configService.Current.CustomMacros ?? [];
            macros = new List<HardwareCatalogItem>(rawMacros.Count);
            for (int i = 0; i < rawMacros.Count; i++)
            {
                var m = rawMacros[i];
                if (string.IsNullOrWhiteSpace(m.Id))
                    continue;
                string macroId = m.Id.StartsWith("Macro:", StringComparison.OrdinalIgnoreCase)
                    ? m.Id
                    : $"Macro:{m.Id}";
                customMacroIds.Add(macroId);
                string safeName = privacyActive
                    ? $"Macro #{i + 1}"
                    : (string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name);
                macros.Add(new HardwareCatalogItem(macroId, safeName, "Macro"));
            }
        }

        // Exclude custom macro bindings from `actions` so they are never duplicated or leaked unredacted under Streamer Privacy.
        var actions = _bindingsService.Bindings
            .Where(b => !string.IsNullOrWhiteSpace(b.ActionId) && !customMacroIds.Contains(b.ActionId))
            .GroupBy(static b => b.ActionId, StringComparer.OrdinalIgnoreCase)
            .Select(static g => g.First())
            .Select(b =>
            {
                var presented = HUDnopy.Localization.DeckTranslations.Present(b, language);
                return new HardwareCatalogItem(
                    b.ActionId,
                    string.IsNullOrWhiteSpace(presented.DisplayName) ? b.ActionId : presented.DisplayName,
                    string.IsNullOrWhiteSpace(presented.Category) ? "General" : presented.Category);
            })
            .OrderBy(static b => b.Category, StringComparer.OrdinalIgnoreCase)
            .ThenBy(static b => b.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var stations = CockpitRadio is { } radio
            ? radio.GetAllStations()
                .Where(static s => !string.IsNullOrWhiteSpace(s.Id))
                .Select(static s => new HardwareCatalogItem(s.Id, string.IsNullOrWhiteSpace(s.Name) ? s.Id : s.Name, "Radio"))
                .ToList()
            : [];

        var st = SettingsTranslations.ForLanguage(language);
        HardwareCatalogItem[] pipPresets =
        [
            new("balanced", st["pipPresetBalanced"], "PIP"),
            new("combat", st["pipPresetCombat"], "PIP"),
            new("tank", st["pipPresetTank"], "PIP"),
            new("escape", st["pipPresetEscape"], "PIP"),
            new("explore", st["pipPresetExplore"], "PIP"),
            new("mining", st["pipPresetMining"], "PIP")
        ];

        var defaultPresets = CommsQuickReplyPreset.CreateDefaults();
        var defaultCommsIds = new HashSet<string>(defaultPresets.Select(static p => p.Id), StringComparer.OrdinalIgnoreCase);
        IReadOnlyList<CommsQuickReplyPreset> rawComms;
        if (CommsHub is not null)
        {
            rawComms = CommsHub.GetSnapshot(maskTargetsAndCmdr: privacyActive, rawState: _fileWatcher.State, maskBody: privacyActive).QuickReplies;
        }
        else
        {
            lock (ConfigService.StateSyncRoot)
            {
                rawComms = _configService.Current.CommsQuickReplies is { Count: > 0 } cfgComms
                    ? cfgComms.Where(static p => p is not null).ToList()
                    : defaultPresets;
            }
        }
        var commsPresets = new List<HardwareCatalogItem>(rawComms.Count);
        for (int i = 0; i < rawComms.Count; i++)
        {
            var p = rawComms[i];
            if (string.IsNullOrWhiteSpace(p.Id))
                continue;
            bool isDefault = defaultCommsIds.Contains(p.Id);
            string label = privacyActive && !isDefault
                ? $"Comms #{i + 1}"
                : (string.IsNullOrWhiteSpace(p.Label) ? p.Id : p.Label);
            commsPresets.Add(new HardwareCatalogItem(p.Id, label, "Comms"));
        }

        HardwareCatalogItem[] covasPresets =
        [
            new("status", st["hardwareCovasStatus"], "COVAS"),
            new("preflight", st["hardwareCovasPreflight"], "COVAS"),
            new("galnet", st["hardwareCovasGalnet"], "COVAS"),
            new("session", st["hardwareCovasSession"], "COVAS"),
            new("clear", st["hardwareCovasClear"], "COVAS")
        ];

        return new HardwareCatalogResponse(
            Actions: actions,
            Macros: macros,
            PipPresets: pipPresets,
            RadioStations: stations,
            IconKeys: HardwareTelemetrySvgRenderer.SupportedIconKeys,
            ActionsEnabled: actionsEnabled,
            Language: language,
            CommsPresets: commsPresets,
            CovasPresets: covasPresets);
    }

    private void MapHardwareAndMetricsEndpoints(WebApplication app)
    {
        app.MapMethods("/metrics", ["GET", "HEAD"], async context =>
        {
            bool promEnabled;
            lock (ConfigService.StateSyncRoot)
                promEnabled = _configService.Current.EnablePrometheusMetrics;
            if (!promEnabled)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            string remoteIp = NormalizeRemoteIp(context.Connection.RemoteIpAddress);
            if (!IsLoopbackIp(remoteIp))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            context.Response.ContentType = PrometheusMetricsBuilder.ContentType;
            context.Response.Headers.CacheControl = "no-store";
            if (HttpMethods.IsHead(context.Request.Method))
                return;

            var (privacySettings, privacyActive, _, _, _, _, _) = GetWebPrivacyFlags();
            string payload = PrometheusMetricsBuilder.Build(_fileWatcher.State, _alertService, privacySettings, privacyActive);
            await context.Response.WriteAsync(payload, Encoding.UTF8, context.RequestAborted).ConfigureAwait(false);
        });

        app.MapGet("/api/hardware/state", async context =>
        {
            var (hwEnabled, accentHex, privacySettings, privacyActive) = ReadHardwareConfigAndPrivacy();
            if (!hwEnabled)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var rawState = _fileWatcher.State;
            var safeState = privacyActive && _streamerPrivacy is not null
                ? _streamerPrivacy.CreateSanitizedSnapshot(rawState, privacySettings, "web")
                : rawState;
            var dto = HardwareTelemetrySnapshotBuilder.Build(safeState, accentHex, BuildHardwareLiveContext(safeState));
            await WriteJsonAsync(context, dto, CoreJsonContext.Default.HardwareTelemetrySnapshot).ConfigureAwait(false);
        });

        app.MapGet("/api/hardware/icon/{key}", async (HttpContext context, string key) =>
        {
            var (hwEnabled, accentHex, privacySettings, privacyActive) = ReadHardwareConfigAndPrivacy();
            if (!hwEnabled)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var rawState = _fileWatcher.State;
            var safeState = privacyActive && _streamerPrivacy is not null
                ? _streamerPrivacy.CreateSanitizedSnapshot(rawState, privacySettings, "web")
                : rawState;
            var dto = HardwareTelemetrySnapshotBuilder.Build(safeState, accentHex, BuildHardwareLiveContext(safeState));
            bool wantsPng = key.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(context.Request.Query["format"], "png", StringComparison.OrdinalIgnoreCase);
            if (wantsPng)
            {
                string cleanKey = key.EndsWith(".png", StringComparison.OrdinalIgnoreCase) ? key[..^4] : key;
                byte[] png = HardwareTelemetrySnapshotBuilder.BuildPngIcon(cleanKey, dto);
                context.Response.ContentType = "image/png";
                context.Response.Headers.CacheControl = "no-store";
                await context.Response.Body.WriteAsync(png, context.RequestAborted).ConfigureAwait(false);
                return;
            }
            string svg = HardwareTelemetrySnapshotBuilder.BuildSvgIcon(key, dto);
            context.Response.ContentType = "image/svg+xml; charset=utf-8";
            context.Response.Headers.CacheControl = "no-store";
            await context.Response.WriteAsync(svg, Encoding.UTF8, context.RequestAborted).ConfigureAwait(false);
        });

        app.MapGet("/api/hardware/catalog", async context =>
        {
            bool hwEnabled;
            bool actionsEnabled;
            lock (ConfigService.StateSyncRoot)
            {
                hwEnabled = _configService.Current.EnableHardwareApi;
                actionsEnabled = _configService.Current.EnableHardwareActions;
            }
            if (!hwEnabled)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            string remoteIp = NormalizeRemoteIp(context.Connection.RemoteIpAddress);
            if (!IsLoopbackIp(remoteIp))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            var (_, privacyActive, _, _, _, _, _) = GetWebPrivacyFlags();
            var catalog = BuildHardwareCatalog(privacyActive, actionsEnabled);
            await WriteJsonAsync(context, catalog, CoreJsonContext.Default.HardwareCatalogResponse).ConfigureAwait(false);
        });

        app.MapPost("/api/hardware/action", async context =>
        {
            bool hwEnabled;
            bool actionsEnabled;
            lock (ConfigService.StateSyncRoot)
            {
                hwEnabled = _configService.Current.EnableHardwareApi;
                actionsEnabled = _configService.Current.EnableHardwareActions;
            }
            if (!hwEnabled || !actionsEnabled)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            string remoteIp = NormalizeRemoteIp(context.Connection.RemoteIpAddress);
            if (!IsLoopbackIp(remoteIp))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            string contentType = context.Request.ContentType ?? "";
            if (!contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
            {
                context.Response.StatusCode = StatusCodes.Status415UnsupportedMediaType;
                await WriteJsonAsync(context, new HardwareActionResult(false, "Content-Type must be application/json."), CoreJsonContext.Default.HardwareActionResult).ConfigureAwait(false);
                return;
            }

            HardwareActionRequest? req;
            using (var doc = await TryReadJsonBodyAsync(context).ConfigureAwait(false))
            {
                if (doc is null)
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new HardwareActionResult(false, "Invalid JSON payload."), CoreJsonContext.Default.HardwareActionResult).ConfigureAwait(false);
                    return;
                }
                string? type = JsonElementExtensions.GetStr(doc.RootElement, "type");
                if (string.IsNullOrWhiteSpace(type))
                {
                    context.Response.StatusCode = StatusCodes.Status400BadRequest;
                    await WriteJsonAsync(context, new HardwareActionResult(false, "Missing 'type' property."), CoreJsonContext.Default.HardwareActionResult).ConfigureAwait(false);
                    return;
                }
                req = new HardwareActionRequest(
                    Type: type,
                    Id: JsonElementExtensions.GetStr(doc.RootElement, "id"),
                    Delta: JsonElementExtensions.GetInt(doc.RootElement, "delta"),
                    Value: JsonElementExtensions.GetInt(doc.RootElement, "value"));
            }

            var result = await ExecuteHardwareActionAsync(req, context.RequestAborted).ConfigureAwait(false);
            if (!result.Success && result.Message.StartsWith("Unsupported hardware action type", StringComparison.Ordinal))
                context.Response.StatusCode = StatusCodes.Status400BadRequest;

            var (privacySettings, privacyActive, _, _, _, _, _) = GetWebPrivacyFlags();
            if (privacyActive && !string.IsNullOrEmpty(result.Message))
            {
                result = result with
                {
                    Message = StreamerPrivacyService.RedactFreeText(result.Message, _fileWatcher.State, privacySettings, "web")
                };
            }
            await WriteJsonAsync(context, result, CoreJsonContext.Default.HardwareActionResult).ConfigureAwait(false);
        });
    }
}
