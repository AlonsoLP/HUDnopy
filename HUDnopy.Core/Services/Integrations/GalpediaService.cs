// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Integrations/GalpediaService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Historical and lore lookup service ("Galpedia") for Elite Dangerous
//              stations combining curated in-game lore with the Wikimedia REST API
//              across all 6 HUDnopy languages and a local disk cache.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace HUDnopy.Services;

/// <summary>
/// Immutable historical/lore entry displayed in the Galpedia panel.
/// </summary>
public sealed record GalpediaEntry(
    string StationName,
    string QueryName,
    string Title,
    string Subtitle,
    string Summary,
    string Source,
    string ArticleUrl,
    string InaraUrl,
    string ThumbnailUrl,
    string Language,
    bool Found);

/// <summary>
/// Resolves historical and lore background ("Galpedia") for Elite Dangerous stations
/// using curated Elite lore + the official Wikipedia REST API in the active HUD language,
/// backed by an in-memory and local JSON disk cache.
/// </summary>
public sealed partial class GalpediaService : IDisposable
{
    private const int MaxCacheEntries = 250;

    [GeneratedRegex(@"^[A-Z0-9]{3}-[A-Z0-9]{3}$", RegexOptions.IgnoreCase, matchTimeoutMilliseconds: 500)]
    private static partial Regex CarrierCallsignRegex();

    [GeneratedRegex(@"\s+\d+$", RegexOptions.None, matchTimeoutMilliseconds: 500)]
    private static partial Regex TrailingDigitsRegex();

    [GeneratedRegex(@"\s+", RegexOptions.None, matchTimeoutMilliseconds: 500)]
    private static partial Regex MultiSpaceRegex();

    private static readonly string[] StationSuffixes =
    [
        "Research Facility", "Research Station", "Research Base", "Research Outpost",
        "Mining Outpost", "Mining Station", "Mining Facility", "Mining Base",
        "Science Facility", "Science Station", "Science Outpost",
        "Military Outpost", "Military Base", "Military Installation",
        "Starport", "Station", "Orbital", "Terminal", "Enterprise", "Settlement",
        "Installation", "Observatory", "Laboratory", "Sanctuary", "Refinery",
        "Outpost", "Gateway", "Landing", "Prospect", "Citadel", "Fortress",
        "Complex", "Facility", "Barracks", "Campsite", "Holdings", "Shipyard",
        "Memorial", "Foundry", "Arsenal", "Bastion", "Retreat", "Heights",
        "Crossing", "Platform", "Exchange", "Colony", "Beacon", "Survey",
        "Vision", "Resort", "Legacy", "Market", "Bazaar", "Square", "Fields",
        "Portal", "Anchor", "Haven", "Relay", "Depot", "Works", "Plant",
        "Mines", "Point", "Plaza", "Court", "Tower", "Spire", "Vault",
        "Bridge", "Grove", "Ranch", "Forge", "Folly", "Crest", "Reach",
        "Port", "Ring", "Dock", "Base", "City", "Keep", "Mine", "Park",
        "Hold", "Rest", "Silo", "Camp", "View", "Farm", "Mill", "Hall",
        "Dome", "Arch", "Pass", "Hub", "Lab"
    ];

    private static readonly Dictionary<string, (string Title, string Subtitle, string Summary, string WikiUrl)> CuratedLore =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["Jameson Memorial"] = (
                "Jameson Memorial",
                "Pilots' Federation HQ · Shinrarta Dezhra",
                "Headquarters of the Pilots' Federation in Shinrarta Dezhra, named in honour of Commander John Jameson—the legendary pilot who deployed the Mycoid weapon against the Thargoids in 3151. Access requires at least one Elite rank and grants a permanent 10% discount on every ship and standard module in the galaxy.",
                "https://elite-dangerous.fandom.com/wiki/Jameson_Memorial"),
            ["Hutton Orbital"] = (
                "Hutton Orbital",
                "Alpha Centauri · 0.22 LY Supercruise Pilgrimage",
                "An iconic outpost orbiting Eden around Proxima Centauri, located 0.22 light-years (~6.78 million Ls) from the Alpha Centauri arrival star. Reaching it requires roughly 90 minutes in supercruise and is famous across the galaxy for the rare Hutton Mug and Centauri Mega Gin—and the classic 'free Anaconda' pilot prank.",
                "https://elite-dangerous.fandom.com/wiki/Hutton_Orbital"),
            ["Jaques Station"] = (
                "Jaques Station",
                "Colonia · Mobile Orbis Starport",
                "Owned and operated by Jaques, a centuries-old cyborg bartender, this modified Orbis starport was fitted with massive engines to attempt a jump to Beagle Point in 3302. A misjump stranded it 22,000 light-years from Sol, sparking the foundation of the Colonia bubble.",
                "https://elite-dangerous.fandom.com/wiki/Jaques_Station"),
            ["Explorer's Anchorage"] = (
                "Explorer's Anchorage",
                "Stuemeae FG-Y d7561 · Sagittarius A*",
                "An Ocellus starport constructed in 3305 just 3.6 light-years from the supermassive black hole Sagittarius A* through the massive Distant Worlds 2 community expedition, serving as humanity's primary deep-space haven at the galactic core.",
                "https://elite-dangerous.fandom.com/wiki/Explorer%27s_Anchorage"),
            ["Darnielle's Progress"] = (
                "Darnielle's Progress",
                "Maia · Pleiades Nebula",
                "One of the earliest planetary ports established in the Pleiades Nebula, historically famous as the primary commercial source of Meta-Alloys required to unlock engineer Felicity Farseer and repair stations damaged by Thargoid Sensor interference.",
                "https://elite-dangerous.fandom.com/wiki/Darnielle%27s_Progress"),
            ["Rackham's Peak"] = (
                "Rackham's Peak",
                "HIP 58832 · Roof of the Galaxy",
                "An outpost perched over 5,000 light-years above the galactic plane—reachable only by Fleet Carrier—built by trillionaire Zachary Rackham as an exclusive luxury bar overlooking the entire Milky Way.",
                "https://elite-dangerous.fandom.com/wiki/Rackham%27s_Peak"),
            ["Abraham Lincoln"] = (
                "Abraham Lincoln",
                "Sol · Earth Orbit Starport",
                "A grand Federation Orbis starport orbiting Earth in the Sol system, named after Abraham Lincoln (1809–1865), the 16th President of the United States. It serves as a prestigious diplomatic and commercial gateway to humanity's cradle.",
                "https://en.wikipedia.org/wiki/Abraham_Lincoln"),
            ["Galileo"] = (
                "Galileo",
                "Sol · Lunar Orbit Starport",
                "An Orbis starport orbiting the Moon in the Sol system, named after Italian astronomer and physicist Galileo Galilei (1564–1642), whose telescopic observations revolutionized astronomy.",
                "https://en.wikipedia.org/wiki/Galileo_Galilei"),
            ["M. Gorbachev"] = (
                "M. Gorbachev",
                "Sol · Earth Orbit Starport",
                "A Federation Orbis starport orbiting Earth in the Sol system, named after Mikhail Gorbachev (1931–2022), the final leader of the Soviet Union and Nobel Peace Prize laureate.",
                "https://en.wikipedia.org/wiki/Mikhail_Gorbachev")
        };

    private readonly HttpClient _http;
    private readonly bool _ownsHttp;
    private readonly string _cachePath;
    private readonly Func<bool> _isEnabled;
    private readonly ConcurrentDictionary<string, GalpediaEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _negativeCacheUntilUtc = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _lifetimeToken;
    private readonly Lock _stateLock = new();
    private readonly Lock _fileLock = new();
    private CancellationTokenSource? _activeLookupCts;
    private GalpediaEntry? _currentEntry;
    private bool _isLoading;
    private string _lastAutoKey = "";
    private int _disposed;

    public event Action? EntryUpdated;

    public GalpediaEntry? CurrentEntry
    {
        get { lock (_stateLock) return _currentEntry; }
    }

    public bool IsLoading
    {
        get { lock (_stateLock) return _isLoading; }
    }

    public GalpediaService(HttpClient? httpClient = null, string? customCachePath = null, Func<bool>? isEnabled = null)
    {
        _lifetimeToken = _disposeCts.Token;
        _ownsHttp = httpClient is null;
        _isEnabled = isEnabled ?? (static () => true);
        _http = httpClient ?? HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(10), allowAutoRedirect: false);
        if (_ownsHttp)
            _http.DefaultRequestHeaders.UserAgent.TryParseAdd($"(Elite Dangerous Telemetry HUD; {HttpClientHeaderDefaults.RepositoryUrl})");

        _cachePath = customCachePath ?? HttpClientHeaderDefaults.GetLocalDataPath("galpedia_cache.json");

        LoadCacheFromDisk();
    }

    /// <summary>
    /// Extracts the searchable historical/biographical subject name from an Elite Dangerous station name.
    /// Returns an empty string for Fleet Carrier callsigns or empty inputs.
    /// </summary>
    public static string ExtractSubjectName(string? stationName)
    {
        if (string.IsNullOrWhiteSpace(stationName))
            return "";

        string clean = stationName.Trim();
        if (IsFleetCarrierName(clean))
            return "";

        // Keep curated lore titles intact
        if (CuratedLore.ContainsKey(clean))
            return clean;

        // Strip trailing numbers like "Hub 2"
        string subject = TrailingDigitsRegex().Replace(clean, "").Trim();

        // Iteratively strip known Elite station suffixes (up to 2 passes for compound suffixes like "Mining Outpost")
        for (int pass = 0; pass < 2; pass++)
        {
            bool stripped = false;
            foreach (string suffix in StationSuffixes)
            {
                if (subject.Length > suffix.Length + 2 &&
                    subject[subject.Length - suffix.Length - 1] == ' ' &&
                    subject.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                {
                    subject = subject[..^(suffix.Length + 1)].Trim();
                    stripped = true;
                    break;
                }
            }
            if (!stripped)
                break;
        }

        // Remove trailing possessive "'s" or "’s" (e.g. "Galileo's" -> "Galileo")
        if (subject.EndsWith("'s", StringComparison.OrdinalIgnoreCase) || subject.EndsWith("’s", StringComparison.OrdinalIgnoreCase))
            subject = subject[..^2].Trim();

        subject = subject.Trim(' ', '-', '·', ',');
        return subject.Length >= 3 ? subject : "";
    }

    /// <summary>
    /// Builds the direct Inara station search URL for a station name.
    /// </summary>
    public static string BuildInaraStationUrl(string? stationName)
    {
        string clean = (stationName ?? "").Trim();
        return string.IsNullOrWhiteSpace(clean)
            ? "https://inara.cz/elite/stations/"
            : InaraSyncClient.BuildDeepLink("station", clean);
    }

    internal static bool IsFleetCarrierName(string clean)
    {
        if (CarrierCallsignRegex().IsMatch(clean))
            return true;

        int paren = clean.LastIndexOf('(');
        return paren > 0 && clean.EndsWith(')') && CarrierCallsignRegex().IsMatch(clean[(paren + 1)..^1].Trim());
    }

    /// <summary>
    /// Automatically resolves Galpedia once per (station, language) pair when docked.
    /// </summary>
    public void RequestAutoLookup(string? stationName, string language)
    {
        if (Volatile.Read(ref _disposed) != 0 || !_isEnabled() || string.IsNullOrWhiteSpace(stationName))
            return;

        string clean = stationName.Trim();
        if (IsFleetCarrierName(clean))
            return;

        string lang = NormalizeWikiLanguage(language);
        string key = $"{lang}|{clean}";
        lock (_stateLock)
        {
            if (string.Equals(_lastAutoKey, key, StringComparison.OrdinalIgnoreCase))
                return;
            _lastAutoKey = key;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return;

                var entry = await LookupStationAsync(clean, language, _lifetimeToken).ConfigureAwait(false);
                if (!entry.Found && !_cache.ContainsKey(key))
                {
                    lock (_stateLock)
                    {
                        if (string.Equals(_lastAutoKey, key, StringComparison.OrdinalIgnoreCase))
                            _lastAutoKey = "";
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Cancelled cleanly during lookup replacement or service shutdown.
            }
            catch (ObjectDisposedException)
            {
                // Disposed cleanly during service shutdown.
            }
            catch (Exception ex)
            {
                lock (_stateLock)
                {
                    if (string.Equals(_lastAutoKey, key, StringComparison.OrdinalIgnoreCase))
                        _lastAutoKey = "";
                }
                AppDiagnosticsLogger.ExternalFailure("Galpedia", $"Background station lookup failed for '{clean}'", ex);
            }
        });
    }

    /// <summary>
    /// Looks up historical/lore information for the specified station name in the requested HUD language.
    /// </summary>
    public async Task<GalpediaEntry> LookupStationAsync(string stationName, string language, CancellationToken cancellationToken = default)
    {
        long lookupSeq = Interlocked.Increment(ref _lookupSequence);
        string cleanStation = (stationName ?? "").Trim();
        string inaraUrl = BuildInaraStationUrl(cleanStation);
        string wikiLang = NormalizeWikiLanguage(language);

        CancellationTokenSource? priorLookupCts = null;
        lock (_stateLock)
        {
            priorLookupCts = _activeLookupCts;
            _activeLookupCts = null;
        }
        if (priorLookupCts is not null)
        {
            try { priorLookupCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(cleanStation))
        {
            var empty = new GalpediaEntry("", "", "", "", "", "", "", inaraUrl, "", language, false);
            SetCurrentEntry(empty, lookupSeq);
            return empty;
        }

        // 1. Check curated Elite Dangerous iconic lore first (works offline and beats stale cache)
        if (CuratedLore.TryGetValue(cleanStation, out var lore))
        {
            var loreEntry = new GalpediaEntry(
                cleanStation,
                cleanStation,
                lore.Title,
                lore.Subtitle,
                lore.Summary,
                "Elite Lore",
                SanitizeHttpsUrl(lore.WikiUrl, "wikipedia.org", "elite-dangerous.fandom.com", "inara.cz"),
                inaraUrl,
                "",
                language,
                true);
            _cache[$"{wikiLang}|{cleanStation}"] = loreEntry;
            _negativeCacheUntilUtc.TryRemove($"{wikiLang}|{cleanStation}", out _);
            SetCurrentEntry(loreEntry, lookupSeq);
            return loreEntry;
        }

        string cacheKey = $"{wikiLang}|{cleanStation}";
        if (_cache.TryGetValue(cacheKey, out var cached))
        {
            if (cached.Found ||
                (_negativeCacheUntilUtc.TryGetValue(cacheKey, out var exp) && DateTimeOffset.UtcNow < exp))
            {
                SetCurrentEntry(cached, lookupSeq);
                return cached;
            }
            _cache.TryRemove(cacheKey, out _);
            _negativeCacheUntilUtc.TryRemove(cacheKey, out _);
        }

        if (!_isEnabled())
        {
            var disabledEntry = new GalpediaEntry(cleanStation, "", cleanStation, "", "", "", "", inaraUrl, "", language, false);
            SetCurrentEntry(disabledEntry, lookupSeq);
            return disabledEntry;
        }

        string subject = ExtractSubjectName(cleanStation);
        if (string.IsNullOrWhiteSpace(subject))
        {
            var notFound = new GalpediaEntry(cleanStation, "", cleanStation, "", "", "", "", inaraUrl, "", language, false);
            SetCurrentEntry(notFound, lookupSeq);
            return notFound;
        }

        CancellationTokenSource? myLookupCts = null;
        CancellationTokenSource? linkedCts = null;
        try
        {
            myLookupCts = new CancellationTokenSource();
            lock (_stateLock)
            {
                if (Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _lookupSequence) != lookupSeq)
                {
                    myLookupCts.Dispose();
                    return new GalpediaEntry(cleanStation, subject, cleanStation, "", "", "", "", inaraUrl, "", language, false);
                }
                _activeLookupCts = myLookupCts;
                _isLoading = true;
            }
            RaiseEntryUpdated();

            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetimeToken, myLookupCts.Token);
            CancellationToken effectiveCt = linkedCts.Token;

            // 2. Try Wikipedia in active HUD language first, then fallback to English if needed
            var (resolved, transientError) = await FetchFromWikipediaAsync(cleanStation, subject, wikiLang, language, inaraUrl, effectiveCt).ConfigureAwait(false);
            if (resolved is null && !transientError && !string.Equals(wikiLang, "en", StringComparison.OrdinalIgnoreCase))
                (resolved, transientError) = await FetchFromWikipediaAsync(cleanStation, subject, "en", language, inaraUrl, effectiveCt).ConfigureAwait(false);

            resolved ??= new GalpediaEntry(cleanStation, subject, cleanStation, "", "", "", "", inaraUrl, "", language, false);
            if (!transientError && Volatile.Read(ref _disposed) == 0)
                SaveToCache(cacheKey, resolved);
            if (Volatile.Read(ref _lookupSequence) == lookupSeq && Volatile.Read(ref _disposed) == 0)
                SetCurrentEntry(resolved, lookupSeq);
            return resolved;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            if (Volatile.Read(ref _lookupSequence) == lookupSeq)
                ForceClearLoading();
            throw;
        }
        catch (OperationCanceledException)
        {
            if (Volatile.Read(ref _lookupSequence) == lookupSeq)
                ForceClearLoading();
            return new GalpediaEntry(cleanStation, subject, cleanStation, "", "", "", "", inaraUrl, "", language, false);
        }
        catch (ObjectDisposedException)
        {
            if (Volatile.Read(ref _lookupSequence) == lookupSeq || Volatile.Read(ref _disposed) != 0)
                ForceClearLoading();
            return new GalpediaEntry(cleanStation, subject, cleanStation, "", "", "", "", inaraUrl, "", language, false);
        }
        catch
        {
            var failed = new GalpediaEntry(cleanStation, subject, cleanStation, "", "", "", "", inaraUrl, "", language, false);
            if (Volatile.Read(ref _lookupSequence) == lookupSeq && Volatile.Read(ref _disposed) == 0)
                SetCurrentEntry(failed, lookupSeq);
            else if (Volatile.Read(ref _lookupSequence) == lookupSeq)
                ForceClearLoading();
            return failed;
        }
        finally
        {
            if (Volatile.Read(ref _lookupSequence) == lookupSeq)
                ForceClearLoading();

            if (myLookupCts is not null)
            {
                lock (_stateLock)
                {
                    if (ReferenceEquals(_activeLookupCts, myLookupCts))
                        _activeLookupCts = null;
                }
            }
            linkedCts?.Dispose();
            myLookupCts?.Dispose();
        }
    }

    private long _lookupSequence;

    private async Task<(GalpediaEntry? Entry, bool TransientError)> FetchFromWikipediaAsync(
        string stationName,
        string subject,
        string wikiLang,
        string hudLanguage,
        string inaraUrl,
        CancellationToken ct)
    {
        // Step A: Direct REST summary lookup
        var (direct, directTransient) = await TryGetSummaryAsync(stationName, subject, subject, wikiLang, hudLanguage, inaraUrl, ct).ConfigureAwait(false);
        if (direct is not null || directTransient)
            return (direct, directTransient);

        // Step B: Search API fallback (prioritizing historical/scientific/astronomy figures for single-word names)
        bool isSingleWord = !subject.Contains(' ', StringComparison.Ordinal);
        string searchQuery = isSingleWord
            ? $"{subject} {GetDisambiguationTerms(wikiLang)}"
            : subject;

        string searchUrl = $"https://{wikiLang}.wikipedia.org/w/api.php?action=query&list=search&srsearch={Uri.EscapeDataString(searchQuery)}&srlimit=3&format=json";
        using var searchResp = await _http.GetAsync(searchUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        if (!searchResp.IsSuccessStatusCode)
        {
            int code = (int)searchResp.StatusCode;
            return (null, code == 429 || code >= 500);
        }

        using var searchDoc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(searchResp.Content, 512 * 1024, ct).ConfigureAwait(false);
        if (searchDoc.RootElement.ValueKind != JsonValueKind.Object ||
            !searchDoc.RootElement.TryGetProperty("query", out var queryEl) ||
            queryEl.ValueKind != JsonValueKind.Object ||
            !queryEl.TryGetProperty("search", out var resultsEl) ||
            resultsEl.ValueKind != JsonValueKind.Array)
            return (null, false);

        string[] sigTokens = subject.Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(static tok => tok.Length >= 3)
            .ToArray();

        foreach (var item in resultsEl.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                continue;
            string title = item.TryGetProperty("title", out var tEl) && tEl.ValueKind == JsonValueKind.String ? tEl.GetString() ?? "" : "";
            if (string.IsNullOrWhiteSpace(title))
                continue;

            // Ensure the candidate title actually relates to our subject token(s)
            bool tokenMatch = title.Contains(subject, StringComparison.OrdinalIgnoreCase) ||
                (sigTokens.Length > 0 && sigTokens.All(tok => title.Contains(tok, StringComparison.OrdinalIgnoreCase)));
            if (!tokenMatch)
                continue;

            var (candidate, candTransient) = await TryGetSummaryAsync(stationName, subject, title, wikiLang, hudLanguage, inaraUrl, ct).ConfigureAwait(false);
            if (candidate is not null || candTransient)
                return (candidate, candTransient);
        }

        return (null, false);
    }

    private async Task<(GalpediaEntry? Entry, bool TransientError)> TryGetSummaryAsync(
        string stationName,
        string subject,
        string pageTitle,
        string wikiLang,
        string hudLanguage,
        string inaraUrl,
        CancellationToken ct)
    {
        string url = $"https://{wikiLang}.wikipedia.org/api/rest_v1/page/summary/{Uri.EscapeDataString(pageTitle.Replace(' ', '_'))}";
        string expectedWikiHost = $"{wikiLang}.wikipedia.org";
        HttpResponseMessage? resp = null;
        try
        {
            for (int hop = 0; hop <= 2; hop++)
            {
                resp = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                int code = (int)resp.StatusCode;
                if (code is 301 or 302 or 303 or 307 or 308 &&
                    hop < 2 &&
                    resp.Headers.Location is { } location &&
                    Uri.TryCreate(url, UriKind.Absolute, out var currentUri) &&
                    Uri.TryCreate(currentUri, location, out var nextUri))
                {
                    string safeNext = SanitizeHttpsUrl(nextUri.AbsoluteUri, expectedWikiHost);
                    if (!string.IsNullOrEmpty(safeNext) &&
                        nextUri.AbsolutePath.StartsWith("/api/rest_v1/page/summary/", StringComparison.Ordinal))
                    {
                        resp.Dispose();
                        resp = null;
                        url = safeNext;
                        continue;
                    }
                    return (null, false);
                }

                if (!resp.IsSuccessStatusCode)
                    return (null, code == 429 || code >= 500);

                break;
            }

            if (resp is null || !resp.IsSuccessStatusCode)
                return (null, false);

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 512 * 1024, ct).ConfigureAwait(false);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            return (null, false);

        string type = root.TryGetProperty("type", out var typeEl) && typeEl.ValueKind == JsonValueKind.String ? typeEl.GetString() ?? "" : "";
        if (!string.Equals(type, "standard", StringComparison.OrdinalIgnoreCase))
            return (null, false);

        string title = root.TryGetProperty("title", out var titleEl) && titleEl.ValueKind == JsonValueKind.String ? titleEl.GetString() ?? "" : "";
        string description = root.TryGetProperty("description", out var descEl) && descEl.ValueKind == JsonValueKind.String ? descEl.GetString() ?? "" : "";
        string extract = root.TryGetProperty("extract", out var extEl) && extEl.ValueKind == JsonValueKind.String ? extEl.GetString() ?? "" : "";
        if (string.IsNullOrWhiteSpace(extract))
            return (null, false);

        string rawArticleUrl = "";
        if (root.TryGetProperty("content_urls", out var cu) && cu.ValueKind == JsonValueKind.Object &&
            cu.TryGetProperty("desktop", out var desk) && desk.ValueKind == JsonValueKind.Object &&
            desk.TryGetProperty("page", out var pageEl) && pageEl.ValueKind == JsonValueKind.String)
        {
            rawArticleUrl = pageEl.GetString() ?? "";
        }
        string articleUrl = SanitizeHttpsUrl(rawArticleUrl, "wikipedia.org", "elite-dangerous.fandom.com", "inara.cz");

        string rawThumbUrl = "";
        if (root.TryGetProperty("thumbnail", out var th) && th.ValueKind == JsonValueKind.Object &&
            th.TryGetProperty("source", out var srcEl) && srcEl.ValueKind == JsonValueKind.String)
        {
            rawThumbUrl = srcEl.GetString() ?? "";
        }
        string thumbUrl = SanitizeHttpsUrl(rawThumbUrl, "wikimedia.org", "wikipedia.org");

        string trimmedSummary = TrimSummary(extract, 520);
        return (new GalpediaEntry(
            stationName,
            subject,
            string.IsNullOrWhiteSpace(title) ? subject : title,
            description,
            trimmedSummary,
            $"Wikipedia ({wikiLang})",
            articleUrl,
            inaraUrl,
            thumbUrl,
            hudLanguage,
            true), false);
        }
        finally
        {
            resp?.Dispose();
        }
    }

    internal static string SanitizeHttpsUrl(string? rawUrl, params string[] allowedHostSuffixes)
    {
        string clean = (rawUrl ?? "").Trim();
        if (!Uri.TryCreate(clean, UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo))
            return "";

        if (allowedHostSuffixes is { Length: > 0 })
        {
            bool hostOk = allowedHostSuffixes.Any(sfx =>
                uri.Host.Equals(sfx, StringComparison.OrdinalIgnoreCase) ||
                uri.Host.EndsWith("." + sfx, StringComparison.OrdinalIgnoreCase));
            if (!hostOk)
                return "";
        }

        return uri.AbsoluteUri;
    }

    private static string GetDisambiguationTerms(string wikiLang) => wikiLang switch
    {
        "es" => "astrónomo OR científico OR astronauta OR explorador OR escritor",
        "fr" => "astronome OR scientifique OR astronaute OR explorateur OR écrivain",
        "de" => "Astronom OR Wissenschaftler OR Astronaut OR Entdecker OR Schriftsteller",
        "ru" => "астроном OR учёный OR космонавт OR исследователь OR писатель",
        "pt" => "astrônomo OR cientista OR astronauta OR explorador OR escritor",
        _ => "astronomer OR scientist OR astronaut OR explorer OR author"
    };

    private static string TrimSummary(string text, int maxChars)
    {
        string clean = MultiSpaceRegex().Replace(text.Trim(), " ");
        if (clean.Length <= maxChars)
            return clean;

        int cut = clean.LastIndexOf('.', maxChars - 1);
        if (cut >= maxChars / 2)
            return clean[..(cut + 1)];
        int limit = Math.Max(0, maxChars);
        if (limit > 0 && char.IsHighSurrogate(clean[limit - 1]))
            limit--;
        return clean[..limit].TrimEnd() + "…";
    }

    private static string NormalizeWikiLanguage(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return "en";
        int dash = language.IndexOf('-');
        string code = (dash > 0 ? language[..dash] : language).Trim().ToLowerInvariant();
        return code is "es" or "en" or "fr" or "de" or "ru" or "pt" ? code : "en";
    }

    private void SetCurrentEntry(GalpediaEntry entry, long expectedSeq)
    {
        lock (_stateLock)
        {
            if (Volatile.Read(ref _lookupSequence) != expectedSeq)
                return;
            if (Volatile.Read(ref _disposed) == 0)
                _currentEntry = entry;
            _isLoading = false;
        }
        RaiseEntryUpdated();
    }

    private void ForceClearLoading()
    {
        bool changed;
        lock (_stateLock)
        {
            changed = _isLoading;
            _isLoading = false;
        }
        if (changed)
            RaiseEntryUpdated();
    }

    private void RaiseEntryUpdated()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        foreach (var handler in Delegate.EnumerateInvocationList(EntryUpdated))
        {
            try { handler(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("Galpedia", $"EntryUpdated subscriber failed: {ex.Message}"); }
        }
    }

    private void SaveToCache(string key, GalpediaEntry entry)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (!_negativeCacheUntilUtc.IsEmpty)
        {
            foreach (var neg in _negativeCacheUntilUtc)
            {
                if (neg.Value <= now)
                {
                    _negativeCacheUntilUtc.TryRemove(neg.Key, out _);
                    if (_cache.TryGetValue(neg.Key, out var existing) && !existing.Found)
                        _cache.TryRemove(neg.Key, out _);
                }
            }
        }

        if (entry.Found)
            _negativeCacheUntilUtc.TryRemove(key, out _);
        else
            _negativeCacheUntilUtc[key] = now.AddMinutes(15);
        _cache[key] = entry;

        int excess = _cache.Count - MaxCacheEntries;
        if (excess > 0)
        {
            int removed = 0;
            foreach (var kv in _cache)
            {
                if (removed >= excess)
                    break;
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (_cache.TryRemove(kv))
                {
                    _negativeCacheUntilUtc.TryRemove(kv.Key, out _);
                    removed++;
                }
            }
        }

        if (!entry.Found)
            return;

        try
        {
            lock (_fileLock)
            {
                string? dir = Path.GetDirectoryName(_cachePath);
                if (!string.IsNullOrWhiteSpace(dir))
                {
                    if (JournalEventHelpers.IsReparsePointPath(dir))
                        return;
                    Directory.CreateDirectory(dir);
                }
                if (JournalEventHelpers.IsReparsePointPath(_cachePath))
                    return;
                var persistent = _cache
                    .Where(static kv => kv.Value is not null && kv.Value.Found)
                    .ToDictionary(static kv => kv.Key, static kv => kv.Value, StringComparer.OrdinalIgnoreCase);
                string json = JsonSerializer.Serialize(persistent);
                string tempPath = $"{_cachePath}.{Guid.NewGuid():N}.tmp";
                try
                {
                    File.WriteAllText(tempPath, json);
                    File.Move(tempPath, _cachePath, overwrite: true);
                }
                finally
                {
                    try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                }
            }
        }
        catch
        {
            // Non-fatal cache persistence failure
        }
    }

    private void LoadCacheFromDisk()
    {
        try
        {
            if (JournalEventHelpers.IsReparsePointPath(_cachePath))
                return;
            var info = new FileInfo(_cachePath);
            if (!info.Exists || info.Length == 0 || info.Length > 2 * 1024 * 1024)
                return;
            string json = File.ReadAllText(_cachePath);
            var loaded = JsonSerializer.Deserialize<Dictionary<string, GalpediaEntry>>(json);
            if (loaded is null)
                return;
            foreach (var kv in loaded.Take(MaxCacheEntries))
            {
                if (kv.Value is null || !kv.Value.Found)
                    continue;
                var sanitized = kv.Value with
                {
                    ArticleUrl = SanitizeHttpsUrl(kv.Value.ArticleUrl, "wikipedia.org", "elite-dangerous.fandom.com", "inara.cz"),
                    InaraUrl = SanitizeHttpsUrl(kv.Value.InaraUrl, "inara.cz") is { Length: > 0 } cleanInara
                        ? cleanInara
                        : BuildInaraStationUrl(kv.Value.StationName),
                    ThumbnailUrl = SanitizeHttpsUrl(kv.Value.ThumbnailUrl, "wikimedia.org", "wikipedia.org")
                };
                _cache[kv.Key] = sanitized;
            }
        }
        catch
        {
            // Ignore corrupt cache
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        CancellationTokenSource? activeCts;
        lock (_stateLock)
        {
            _isLoading = false;
            activeCts = _activeLookupCts;
            _activeLookupCts = null;
        }
        if (activeCts is not null)
        {
            try { activeCts.Cancel(); } catch (ObjectDisposedException) { }
        }

        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        try { _disposeCts.Dispose(); } catch { }
        if (_ownsHttp)
            _http.Dispose();
    }
}
