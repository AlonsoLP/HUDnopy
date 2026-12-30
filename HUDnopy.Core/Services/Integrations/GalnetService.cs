// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Integrations/GalnetService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Multi-language GalNet News feed client backed by Frontier CMS.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;

namespace HUDnopy.Services;

/// <summary>
/// Multi-language GalNet News feed client backed by Frontier CMS.
/// </summary>
public sealed record GalnetArticle(string Id, string DateDisplay, string Title, string Body);

public sealed partial class GalnetService : IDisposable
{
    private readonly HttpClient _httpClient;
    private readonly Lock _lock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private GalnetArticle[] _articles = Array.Empty<GalnetArticle>();
    private long _refreshSeq;
    private int _disposed;

    public IReadOnlyList<GalnetArticle> Articles => Volatile.Read(ref _articles);

    public event Action? ArticlesUpdated;

    public GalnetService()
    {
        _lifetimeToken = _disposeCts.Token;
        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(15), allowAutoRedirect: false);
    }

    public async Task<(bool Success, string Message)> RefreshAsync(string interfaceLanguage, CancellationToken ct = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Service disposed");

        long seq = Interlocked.Increment(ref _refreshSeq);
        string cmsLang = interfaceLanguage switch
        {
            "es-ES" => "es-ES",
            "fr-FR" => "fr-FR",
            "de-DE" => "de-DE",
            "ru-RU" => "ru-RU",
            _ => "en-GB"
        };

        (bool Success, List<GalnetArticle> Articles, string Error) result;
        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _lifetimeToken);
            CancellationToken effectiveCt = linkedCts.Token;

            result = await FetchFeedAsync(cmsLang, effectiveCt).ConfigureAwait(false);
            if ((!result.Success || result.Articles.Count == 0) &&
                cmsLang != "en-GB" &&
                !effectiveCt.IsCancellationRequested &&
                Volatile.Read(ref _disposed) == 0)
            {
                result = await FetchFeedAsync("en-GB", effectiveCt).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, SettingsTranslations.ForLanguage(interfaceLanguage)["galnetCancelledMsg"]);
        }
        catch (ObjectDisposedException)
        {
            return (false, SettingsTranslations.ForLanguage(interfaceLanguage)["galnetServiceClosedMsg"]);
        }

        if (result.Success)
        {
            bool shouldUpdate;
            lock (_lock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return (false, "Service disposed");
                if (seq != Interlocked.Read(ref _refreshSeq))
                    return (false, SettingsTranslations.ForLanguage(interfaceLanguage)["galnetSupersededMsg"]);

                GalnetArticle[] current = Volatile.Read(ref _articles);
                shouldUpdate = result.Articles.Count > 0 || current.Length == 0;
                if (shouldUpdate)
                    Volatile.Write(ref _articles, result.Articles.ToArray());
            }
            if (shouldUpdate && Volatile.Read(ref _disposed) == 0)
                RaiseArticlesUpdated();
            return (true, $"GalNet: {result.Articles.Count}");
        }

        return (false, result.Error);
    }

    private async Task<(bool Success, List<GalnetArticle> Articles, string Error)> FetchFeedAsync(string cmsLang, CancellationToken ct)
    {
        string url = $"https://cms.zaonce.net/{cmsLang}/jsonapi/node/galnet_article?sort=-published_at&page[limit]=15";
        try
        {
            using var resp = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, new List<GalnetArticle>(), $"GalNet HTTP {(int)resp.StatusCode}");

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 2 * 1024 * 1024, ct).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("data", out var dataArr) ||
                dataArr.ValueKind != JsonValueKind.Array)
                return (false, new List<GalnetArticle>(), "GalNet: formato inesperado");

            var list = new List<GalnetArticle>();
            foreach (var node in dataArr.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Object)
                    continue;
                string id = node.TryGetProperty("id", out var idP) && idP.ValueKind == JsonValueKind.String ? (idP.GetString() ?? "") : "";
                if (!node.TryGetProperty("attributes", out var attr) || attr.ValueKind != JsonValueKind.Object)
                    continue;

                string rawTitle = attr.TryGetProperty("title", out var tP) && tP.ValueKind == JsonValueKind.String ? (tP.GetString() ?? "") : "";
                string rawDate = attr.TryGetProperty("field_galnet_date", out var dP) && dP.ValueKind == JsonValueKind.String ? (dP.GetString() ?? "") : "";
                string bodyRaw = "";
                if (attr.TryGetProperty("body", out var bObj) && bObj.ValueKind == JsonValueKind.Object &&
                    bObj.TryGetProperty("value", out var bVal) && bVal.ValueKind == JsonValueKind.String)
                {
                    bodyRaw = bVal.GetString() ?? "";
                }

                string title = CleanPlainText(rawTitle);
                string date = CleanPlainText(rawDate);
                if (string.IsNullOrWhiteSpace(title))
                    continue;

                string cleanBody = CleanHtml(bodyRaw);
                list.Add(new GalnetArticle(id, date, title, cleanBody));
            }

            return (true, list, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException) when (Volatile.Read(ref _disposed) != 0)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.ExternalFailure("GalNet", "Feed fetch failed", ex);
            return (false, new List<GalnetArticle>(), $"GalNet: {AppDiagnosticsLogger.SanitizeText(ex.Message)}");
        }
    }

    [GeneratedRegex(@"<!--[\s\S]*?-->|<script\b[^>]*>[\s\S]*?</script\s*>|<style\b[^>]*>[\s\S]*?</style\s*>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 500)]
    private static partial Regex HtmlNoiseBlockRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 500)]
    private static partial Regex HtmlBrRegex();

    [GeneratedRegex(@"</p>", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 500)]
    private static partial Regex HtmlParagraphEndRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.None, matchTimeoutMilliseconds: 500)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"\n{3,}", RegexOptions.None, matchTimeoutMilliseconds: 500)]
    private static partial Regex ExcessNewlinesRegex();

    internal static string CleanPlainText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        string text = HtmlNoiseBlockRegex().Replace(raw, "");
        text = HtmlTagRegex().Replace(text, "");
        text = System.Net.WebUtility.HtmlDecode(text);
        text = HtmlNoiseBlockRegex().Replace(text, "");
        text = HtmlTagRegex().Replace(text, "");
        return text.Replace('\u00A0', ' ').Trim();
    }

    internal static string CleanHtml(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        string text = raw.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        text = HtmlNoiseBlockRegex().Replace(text, "");
        text = HtmlBrRegex().Replace(text, "\n");
        text = HtmlParagraphEndRegex().Replace(text, "\n\n");
        text = HtmlTagRegex().Replace(text, "");
        text = System.Net.WebUtility.HtmlDecode(text);
        text = HtmlNoiseBlockRegex().Replace(text, "");
        text = HtmlTagRegex().Replace(text, "");
        text = text
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Replace('\u00A0', ' ');
        return ExcessNewlinesRegex().Replace(text, "\n\n").Trim();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _disposeCts.Dispose(); } catch { }
        _httpClient.Dispose();
    }

    internal void SetArticlesForTest(IReadOnlyList<GalnetArticle> articles)
    {
        lock (_lock)
            Volatile.Write(ref _articles, articles is { Count: > 0 } ? [.. articles] : Array.Empty<GalnetArticle>());
        RaiseArticlesUpdated();
    }

    private void RaiseArticlesUpdated()
    {
        foreach (var handler in Delegate.EnumerateInvocationList(ArticlesUpdated))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("GalNet", $"ArticlesUpdated subscriber failed: {ex.Message}"); }
        }
    }
}
