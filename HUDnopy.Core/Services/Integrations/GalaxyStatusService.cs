// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/GalaxyStatusService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Polls EDSM Elite Dangerous server status and EliteBGS v5 galaxy
//              tick timestamps for dashboard and BGS display.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HUDnopy.Services;

/// <summary>
/// Immutable snapshot of Elite Dangerous server status and the latest BGS galaxy tick.
/// </summary>
public sealed record GalaxyStatusSnapshot(
    string ServerMessage,
    string ServerType,
    string ServerLastUpdate,
    DateTimeOffset? LastBgsTickUtc,
    DateTimeOffset LastCheckedUtc)
{
    public static GalaxyStatusSnapshot Empty { get; } = new("", "", "", null, DateTimeOffset.MinValue);
}

/// <summary>
/// Polls EDSM Elite Dangerous server status and EliteBGS v5 galaxy tick timestamps.
/// </summary>
public sealed class GalaxyStatusService : IDisposable
{
    private const string EdsmServerStatusUrl = "https://www.edsm.net/api-status-v1/elite-server";
    private const string EdcdTickUrl = "https://tick.edcd.io/api/tick";
    private const string EliteBgsTicksUrl = "https://elitebgs.app/api/ebgs/v5/ticks";
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(10);

    private readonly HttpClient _httpClient;
    private readonly PeriodicTimer _timer;
    private readonly CancellationTokenSource _loopCts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private GalaxyStatusSnapshot _current = GalaxyStatusSnapshot.Empty;
    private int _disposed;

    public GalaxyStatusSnapshot Current => Volatile.Read(ref _current);

    /// <summary>
    /// Raised whenever server status or BGS tick data is refreshed.
    /// </summary>
    public event Action<GalaxyStatusSnapshot>? StatusUpdated;

    public GalaxyStatusService(bool autoStart = true)
    {
        _lifetimeToken = _loopCts.Token;
        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(12), allowAutoRedirect: false);
        _timer = new PeriodicTimer(RefreshInterval);
        if (autoStart)
            _ = Task.Run(RunRefreshLoopAsync);
    }

    private async Task RunRefreshLoopAsync()
    {
        try
        {
            await Task.Delay(1500, _lifetimeToken).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    await RefreshAsync(_lifetimeToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppDiagnosticsLogger.ExternalFailure("GalaxyStatus", "Initial galaxy status refresh failed", ex);
                }
            }

            while (await _timer.WaitForNextTickAsync(_lifetimeToken).ConfigureAwait(false))
            {
                try
                {
                    await RefreshAsync(_lifetimeToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    AppDiagnosticsLogger.ExternalFailure("GalaxyStatus", "Galaxy status loop iteration failed", ex);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Clean shutdown
        }
        catch (ObjectDisposedException)
        {
            // Disposed during shutdown
        }
    }

    /// <summary>
    /// Fetches live Elite Dangerous server status and the latest BGS tick timestamp.
    /// </summary>
    public async Task<GalaxyStatusSnapshot> RefreshAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return Current;

        CancellationTokenSource? linkedCts = null;
        bool acquired = false;
        GalaxyStatusSnapshot? publishedNext = null;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            acquired = await _refreshLock.WaitAsync(0, effectiveCt).ConfigureAwait(false);
            if (!acquired)
                return Current;

            var serverTask = FetchServerStatusAsync(effectiveCt);
            var tickTask = FetchLastBgsTickAsync(effectiveCt);
            await Task.WhenAll(serverTask, tickTask).ConfigureAwait(false);

            var (msg, type, lastUpd) = await serverTask.ConfigureAwait(false);
            DateTimeOffset? tickUtc = await tickTask.ConfigureAwait(false);

            var prev = Current;
            bool gotServer = !string.IsNullOrWhiteSpace(msg) || !string.IsNullOrWhiteSpace(type) || !string.IsNullOrWhiteSpace(lastUpd);
            if ((!gotServer && !tickUtc.HasValue) || Volatile.Read(ref _disposed) != 0)
                return prev;

            var next = new GalaxyStatusSnapshot(
                string.IsNullOrWhiteSpace(msg) ? prev.ServerMessage : msg,
                string.IsNullOrWhiteSpace(type) ? prev.ServerType : type,
                string.IsNullOrWhiteSpace(lastUpd) ? prev.ServerLastUpdate : lastUpd,
                tickUtc ?? prev.LastBgsTickUtc,
                DateTimeOffset.UtcNow);

            Volatile.Write(ref _current, next);
            publishedNext = next;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Current;
        }
        catch (ObjectDisposedException)
        {
            return Current;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.ExternalFailure("GalaxyStatus", "Refresh failed", ex);
            return Current;
        }
        finally
        {
            if (acquired)
            {
                try { _refreshLock.Release(); } catch (ObjectDisposedException) { }
            }
            linkedCts?.Dispose();
        }

        if (publishedNext is not null && Volatile.Read(ref _disposed) == 0)
        {
            var handlers = StatusUpdated;
            if (handlers is not null)
            {
                foreach (Action<GalaxyStatusSnapshot> handler in handlers.GetInvocationList())
                {
                    try { handler(publishedNext); }
                    catch (Exception ex) { AppDiagnosticsLogger.ExternalFailure("GalaxyStatus", "StatusUpdated subscriber failed", ex); }
                }
            }
            return publishedNext;
        }

        return Current;
    }

    private async Task<(string Message, string Type, string LastUpdate)> FetchServerStatusAsync(CancellationToken ct)
    {
        try
        {
            using var resp = await _httpClient.GetAsync(EdsmServerStatusUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return ("", "", "");

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 512 * 1024, ct).ConfigureAwait(false);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return ("", "", "");

            string message = root.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString() ?? ""
                : "";
            string type = root.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                ? t.GetString() ?? ""
                : "";
            string lastUpdate = root.TryGetProperty("lastUpdate", out var u) && u.ValueKind == JsonValueKind.String
                ? u.GetString() ?? ""
                : "";

            return (message, type, lastUpdate);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return ("", "", "");
        }
    }

    private async Task<DateTimeOffset?> FetchLastBgsTickAsync(CancellationToken ct)
    {
        // Primary: Official EDCD Tick Detector (https://tick.edcd.io/api/tick -> ISO 8601 UTC string)
        try
        {
            using var resp = await _httpClient.GetAsync(EdcdTickUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                string raw = (await HttpClientHeaderDefaults.ReadBoundedStringAsync(resp.Content, 512 * 1024, ct).ConfigureAwait(false)).Trim().TrimStart('\uFEFF');
                string? candidate = raw;
                if (raw.StartsWith('"'))
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.ValueKind == JsonValueKind.String)
                        candidate = doc.RootElement.GetString();
                }
                else if (raw.StartsWith('{'))
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (doc.RootElement.TryGetProperty("TIME", out var tp) && tp.ValueKind == JsonValueKind.String)
                            candidate = tp.GetString();
                        else if (doc.RootElement.TryGetProperty("time", out var t2) && t2.ValueKind == JsonValueKind.String)
                            candidate = t2.GetString();
                    }
                }

                if (!string.IsNullOrWhiteSpace(candidate) &&
                    DateTimeOffset.TryParse(candidate, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                {
                    return parsed.ToUniversalTime();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Ignore transient network failures; fall back to EliteBGS v5 below.
        }

        // Fallback: EliteBGS v5 ticks endpoint
        try
        {
            using var resp = await _httpClient.GetAsync(EliteBgsTicksUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 512 * 1024, ct).ConfigureAwait(false);
                var root = doc.RootElement;

                JsonElement? firstEntry = null;
                if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
                {
                    firstEntry = root[0];
                }
                else if (root.ValueKind == JsonValueKind.Object &&
                         root.TryGetProperty("docs", out var docs) &&
                         docs.ValueKind == JsonValueKind.Array &&
                         docs.GetArrayLength() > 0)
                {
                    firstEntry = docs[0];
                }

                if (firstEntry is { ValueKind: JsonValueKind.Object } entry)
                {
                    string? rawTime = null;
                    if (entry.TryGetProperty("time", out var t) && t.ValueKind == JsonValueKind.String)
                        rawTime = t.GetString();
                    else if (entry.TryGetProperty("updated_at", out var u) && u.ValueKind == JsonValueKind.String)
                        rawTime = u.GetString();

                    if (!string.IsNullOrWhiteSpace(rawTime) &&
                        DateTimeOffset.TryParse(rawTime, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
                    {
                        return parsed.ToUniversalTime();
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // Ignore transient network failures; previous cached value remains valid.
        }

        return null;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { _loopCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _timer.Dispose(); } catch { }
        try { _loopCts.Dispose(); } catch { }
        _httpClient.Dispose();
    }
}
