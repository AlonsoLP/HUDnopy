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
using System.Linq;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using HUDnopy.Models;

namespace HUDnopy.Services;

public partial class WebServerService
{
    private static readonly HardwareCatalogItem[] DefaultPipPresets =
    [
        new("balanced", "Balanced (2/2/2)", "PIP"),
        new("combat", "Combat (WEP+)", "PIP"),
        new("tank", "Tank / Shields (SYS+)", "PIP"),
        new("escape", "Escape (SYS/ENG)", "PIP"),
        new("explore", "Explore (ENG+)", "PIP"),
        new("mining", "Mining (WEP/ENG)", "PIP")
    ];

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
                _radioVolumeSaveTimer = new System.Threading.Timer(_ => FlushRadioVolumeConfigSave(), null, 500, Timeout.Infinite);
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
    /// Closes and removes all connected <c>/ws/hardware</c> clients (e.g. when Hardware API is disabled).
    /// </summary>
    public void CloseHardwareSockets()
    {
        Volatile.Write(ref _lastHardwareBroadcastBytes, null);
        if (_hardwareSockets.IsEmpty)
            return;
        foreach (var (id, _) in _hardwareSockets)
        {
            if (_hardwareSockets.TryRemove(id, out var removed))
                _ = CloseClientSafelyAsync(removed, WebSocketCloseStatus.NormalClosure, "Hardware API disabled");
        }
    }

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

    private HardwareLiveContext BuildHardwareLiveContext(ShipState state)
    {
        bool radioPlaying = false;
        int radioVolume = 80;
        if (CockpitRadio is { } radio)
        {
            try
            {
                var rs = radio.GetStatus();
                radioPlaying = rs.IsPlaying;
                radioVolume = rs.VolumePercent;
            }
            catch { }
        }

        int sarPods = 0;
        try
        {
            sarPods = SearchAndRescueService.AnalyzeCargo(state).TotalSarTons;
        }
        catch { }

        var (alertsCount, _, warningCount, criticalCount) = _alertService.GetActiveBannerSeverityCounts();
        string highestSeverity = alertsCount == 0
            ? "none"
            : (criticalCount > 0 ? "critical" : (warningCount > 0 ? "warning" : "information"));

        return new HardwareLiveContext(
            RadioPlaying: radioPlaying,
            RadioVolume: radioVolume,
            SarPodsCount: sarPods,
            ActiveAlertsCount: alertsCount,
            HighestAlertSeverity: highestSeverity);
    }

    private async Task<(bool Success, string Message)> ExecutePipPresetSequenceAsync(string preset, CancellationToken ct)
    {
        if (!await _pipPresetLock.WaitAsync(TimeSpan.FromMilliseconds(250), ct).ConfigureAwait(false))
            return (false, "PIP sequence already in progress.");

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

        return new HardwareCatalogResponse(
            Actions: actions,
            Macros: macros,
            PipPresets: DefaultPipPresets,
            RadioStations: stations,
            IconKeys: HardwareTelemetrySvgRenderer.SupportedIconKeys,
            ActionsEnabled: actionsEnabled);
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
            bool hwEnabled;
            string accentHex;
            lock (ConfigService.StateSyncRoot)
            {
                hwEnabled = _configService.Current.EnableHardwareApi;
                accentHex = _configService.Current.ThemeAccentHex;
            }
            if (!hwEnabled)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var (privacySettings, privacyActive, _, _, _, _, _) = GetWebPrivacyFlags();
            var rawState = _fileWatcher.State;
            var safeState = privacyActive && _streamerPrivacy is not null
                ? _streamerPrivacy.CreateSanitizedSnapshot(rawState, privacySettings, "web")
                : rawState;
            var dto = HardwareTelemetrySnapshotBuilder.Build(safeState, accentHex, BuildHardwareLiveContext(safeState));
            await WriteJsonAsync(context, dto, CoreJsonContext.Default.HardwareTelemetrySnapshot).ConfigureAwait(false);
        });

        app.MapGet("/api/hardware/icon/{key}", async (HttpContext context, string key) =>
        {
            bool hwEnabled;
            string accentHex;
            lock (ConfigService.StateSyncRoot)
            {
                hwEnabled = _configService.Current.EnableHardwareApi;
                accentHex = _configService.Current.ThemeAccentHex;
            }
            if (!hwEnabled)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var (privacySettings, privacyActive, _, _, _, _, _) = GetWebPrivacyFlags();
            var rawState = _fileWatcher.State;
            var safeState = privacyActive && _streamerPrivacy is not null
                ? _streamerPrivacy.CreateSanitizedSnapshot(rawState, privacySettings, "web")
                : rawState;
            var dto = HardwareTelemetrySnapshotBuilder.Build(safeState, accentHex, BuildHardwareLiveContext(safeState));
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
