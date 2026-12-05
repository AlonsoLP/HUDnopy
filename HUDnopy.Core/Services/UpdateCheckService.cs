// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/UpdateCheckService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in GitHub Releases version checker comparing latest published tag
//              against the running HUDnopy semantic version.
// -----------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace HUDnopy.Services;

/// <summary>
/// Result of checking GitHub Releases for a newer HUDnopy version.
/// </summary>
public sealed record UpdateCheckResult(
    bool Success,
    bool UpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string ReleaseUrl,
    string Message);

/// <summary>
/// Checks GitHub Releases API for newer versions of HUDnopy (strictly opt-in or manual trigger).
/// </summary>
public static class UpdateCheckService
{
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/AlonsoLP/HUDnopy/releases/latest";
    private const string ReleasesPageUrl = "https://github.com/AlonsoLP/HUDnopy/releases/latest";

    private static readonly HttpClient SharedHttp = CreateGitHubHttpClient();

    private static HttpClient CreateGitHubHttpClient()
    {
        var client = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(10), allowAutoRedirect: false);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    /// <summary>
    /// Queries GitHub Releases for the latest published tag and compares it with the running version.
    /// </summary>
    public static async Task<UpdateCheckResult> CheckLatestReleaseAsync(CancellationToken ct = default)
    {
        string current = HttpClientHeaderDefaults.ProductVersion;
        try
        {
            using var resp = await SharedHttp.GetAsync(LatestReleaseApiUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return new(false, false, current, current, ReleasesPageUrl, $"GitHub HTTP {(int)resp.StatusCode}");

            using var doc = await HttpClientHeaderDefaults.ReadBoundedJsonAsync(resp.Content, 512 * 1024, ct).ConfigureAwait(false);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                return new(false, false, current, current, ReleasesPageUrl, "Unexpected GitHub release payload.");

            string tag = doc.RootElement.TryGetProperty("tag_name", out var tp) && tp.ValueKind == JsonValueKind.String
                ? (tp.GetString() ?? "").Trim()
                : "";
            string rawHtmlUrl = doc.RootElement.TryGetProperty("html_url", out var up) && up.ValueKind == JsonValueKind.String
                ? (up.GetString() ?? ReleasesPageUrl)
                : ReleasesPageUrl;
            string htmlUrl = SanitizeReleaseUrl(rawHtmlUrl);

            if (string.IsNullOrWhiteSpace(tag))
                return new(false, false, current, current, ReleasesPageUrl, "No release tag found.");

            bool newer = IsNewerVersion(current, tag);
            string cleanLatest = StripSingleVPrefix(tag);
            string msg = newer
                ? $"v{cleanLatest} available (current v{current})"
                : $"Up to date (v{current})";
            return new(true, newer, current, cleanLatest, htmlUrl, msg);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.ExternalFailure("UpdateCheck", "Release check failed", ex);
            return new(false, false, current, current, ReleasesPageUrl, ex.Message);
        }
    }

    internal static string SanitizeReleaseUrl(string? rawUrl)
    {
        string clean = (rawUrl ?? "").Trim();
        if (Uri.TryCreate(clean, UriKind.Absolute, out var parsedUrl) &&
            parsedUrl.Scheme == Uri.UriSchemeHttps &&
            parsedUrl.IsDefaultPort &&
            string.IsNullOrEmpty(parsedUrl.UserInfo) &&
            string.IsNullOrEmpty(parsedUrl.Query) &&
            string.IsNullOrEmpty(parsedUrl.Fragment) &&
            string.Equals(parsedUrl.Host, "github.com", StringComparison.OrdinalIgnoreCase) &&
            (string.Equals(parsedUrl.AbsolutePath, "/AlonsoLP/HUDnopy/releases/latest", StringComparison.OrdinalIgnoreCase) ||
             (parsedUrl.AbsolutePath.StartsWith("/AlonsoLP/HUDnopy/releases/tag/", StringComparison.OrdinalIgnoreCase) &&
              parsedUrl.AbsolutePath.Length > "/AlonsoLP/HUDnopy/releases/tag/".Length)))
        {
            return parsedUrl.AbsoluteUri;
        }
        return ReleasesPageUrl;
    }

    /// <summary>
    /// Compares two semantic version strings (handling a single leading 'v', 2/3/4 segments, and SemVer 2.0.0 pre-releases).
    /// </summary>
    public static bool IsNewerVersion(string currentVersion, string latestTag)
    {
        if (!TryParseSemVer(currentVersion, out var cur, out var curPre) ||
            !TryParseSemVer(latestTag, out var lat, out var latPre))
            return false;
        if (lat != cur)
            return lat > cur;

        if (latPre.Length == 0 && curPre.Length == 0)
            return false;
        if (curPre.Length > 0 && latPre.Length == 0)
            return true;
        if (curPre.Length == 0 && latPre.Length > 0)
            return false;

        int minLen = Math.Min(curPre.Length, latPre.Length);
        for (int i = 0; i < minLen; i++)
        {
            string segCur = curPre[i];
            string segLat = latPre[i];
            if (segCur == segLat)
                continue;

            bool curIsNum = long.TryParse(segCur, NumberStyles.None, CultureInfo.InvariantCulture, out long numCur);
            bool latIsNum = long.TryParse(segLat, NumberStyles.None, CultureInfo.InvariantCulture, out long numLat);
            if (curIsNum && latIsNum)
                return numLat > numCur;
            if (curIsNum != latIsNum)
                return curIsNum;
            return string.CompareOrdinal(segCur, segLat) < 0;
        }

        return latPre.Length > curPre.Length;
    }

    private static string StripSingleVPrefix(string? raw)
    {
        string trimmed = (raw ?? "").Trim();
        return trimmed.Length > 0 && (trimmed[0] == 'v' || trimmed[0] == 'V')
            ? trimmed[1..]
            : trimmed;
    }

    private static bool TryParseSemVer(string raw, out Version version, out string[] preRelease)
    {
        version = new Version(0, 0, 0, 0);
        preRelease = Array.Empty<string>();
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        string clean = StripSingleVPrefix(raw);
        int plus = clean.IndexOf('+');
        if (plus >= 0) clean = clean[..plus];
        int dash = clean.IndexOf('-');
        if (dash >= 0)
        {
            string suffix = clean[(dash + 1)..];
            if (string.IsNullOrEmpty(suffix))
                return false;
            string[] parts = suffix.Split('.');
            if (Array.Exists(parts, string.IsNullOrEmpty))
                return false;
            preRelease = parts;
            clean = clean[..dash];
        }
        if (!Version.TryParse(clean, out var parsed) || parsed is null)
            return false;
        version = new Version(
            parsed.Major,
            parsed.Minor,
            parsed.Build < 0 ? 0 : parsed.Build,
            parsed.Revision < 0 ? 0 : parsed.Revision);
        return true;
    }
}
