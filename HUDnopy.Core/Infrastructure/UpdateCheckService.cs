// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Infrastructure/UpdateCheckService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in GitHub Releases version checker, release notes parser,
//              and verified installer downloader for HUDnopy.
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;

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
    string Message,
    string ReleaseName = "",
    string ReleaseNotes = "",
    string PublishedAtUtc = "",
    string InstallerAssetName = "",
    string InstallerDownloadUrl = "",
    long InstallerSizeBytes = 0,
    string InstallerSha256 = "");

/// <summary>
/// Checks GitHub Releases API for newer versions of HUDnopy (strictly opt-in or manual trigger)
/// and optionally downloads + verifies the signed/checksummed Windows installer asset.
/// </summary>
public static class UpdateCheckService
{
    private const string LatestReleaseApiUrl = "https://api.github.com/repos/AlonsoLP/HUDnopy/releases/latest";
    private const string ReleasesPageUrl = "https://github.com/AlonsoLP/HUDnopy/releases/latest";
    private const long MaxInstallerBytes = 250L * 1024L * 1024L;
    private const int MaxReleaseNotesChars = 16 * 1024;
    private const int MaxDownloadRedirects = 3;

    private static readonly HttpClient SharedHttp = CreateGitHubHttpClient();

    private static HttpClient CreateGitHubHttpClient()
    {
        var client = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromSeconds(10), allowAutoRedirect: false);
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        client.DefaultRequestHeaders.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        return client;
    }

    /// <summary>
    /// Queries GitHub Releases for the latest published tag, release notes, and installer asset metadata.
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
            return ParseReleaseJson(doc.RootElement, current);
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

    /// <summary>
    /// Parses a GitHub Releases API JSON object into an <see cref="UpdateCheckResult"/>.
    /// </summary>
    public static UpdateCheckResult ParseReleaseJson(JsonElement root, string currentVersion)
    {
        string current = string.IsNullOrWhiteSpace(currentVersion)
            ? HttpClientHeaderDefaults.ProductVersion
            : currentVersion.Trim();

        if (root.ValueKind != JsonValueKind.Object)
            return new(false, false, current, current, ReleasesPageUrl, "Unexpected GitHub release payload.");

        string tag = root.TryGetProperty("tag_name", out var tp) && tp.ValueKind == JsonValueKind.String
            ? (tp.GetString() ?? "").Trim()
            : "";
        string rawHtmlUrl = root.TryGetProperty("html_url", out var up) && up.ValueKind == JsonValueKind.String
            ? (up.GetString() ?? ReleasesPageUrl)
            : ReleasesPageUrl;
        string htmlUrl = SanitizeReleaseUrl(rawHtmlUrl);

        if (string.IsNullOrWhiteSpace(tag))
            return new(false, false, current, current, ReleasesPageUrl, "No release tag found.");

        string releaseName = root.TryGetProperty("name", out var np) && np.ValueKind == JsonValueKind.String
            ? (np.GetString() ?? "").Trim()
            : "";
        string rawBody = root.TryGetProperty("body", out var bp) && bp.ValueKind == JsonValueKind.String
            ? (bp.GetString() ?? "").Trim()
            : "";
        string releaseNotes = rawBody.Length > MaxReleaseNotesChars
            ? rawBody[..MaxReleaseNotesChars] + "\n..."
            : rawBody;
        string publishedAt = root.TryGetProperty("published_at", out var pp) && pp.ValueKind == JsonValueKind.String
            ? (pp.GetString() ?? "").Trim()
            : "";

        string assetName = "";
        string assetUrl = "";
        long assetSize = 0;
        string assetSha256 = "";

        if (root.TryGetProperty("assets", out var assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
        {
            int bestScore = -1;
            foreach (var asset in assetsProp.EnumerateArray())
            {
                if (asset.ValueKind != JsonValueKind.Object)
                    continue;
                string name = asset.TryGetProperty("name", out var anp) && anp.ValueKind == JsonValueKind.String
                    ? (anp.GetString() ?? "").Trim()
                    : "";
                string rawDl = asset.TryGetProperty("browser_download_url", out var adp) && adp.ValueKind == JsonValueKind.String
                    ? (adp.GetString() ?? "").Trim()
                    : "";
                string safeDl = SanitizeInstallerAssetUrl(rawDl);
                if (string.IsNullOrEmpty(safeDl) || string.IsNullOrEmpty(name))
                    continue;

                int score = ScoreInstallerAssetName(name);
                if (score <= bestScore)
                    continue;

                long size = asset.TryGetProperty("size", out var asp) &&
                            asp.ValueKind == JsonValueKind.Number &&
                            asp.TryGetInt64(out long parsedSize) &&
                            parsedSize > 0
                    ? parsedSize
                    : 0;
                string digest = asset.TryGetProperty("digest", out var adig) && adig.ValueKind == JsonValueKind.String
                    ? ExtractSha256Hex(adig.GetString())
                    : "";

                bestScore = score;
                assetName = name;
                assetUrl = safeDl;
                assetSize = size;
                assetSha256 = digest;
            }
        }

        bool newer = IsNewerVersion(current, tag);
        string cleanLatest = StripSingleVPrefix(tag);
        string msg = newer
            ? $"v{cleanLatest} available (current v{current})"
            : $"Up to date (v{current})";

        return new UpdateCheckResult(
            true,
            newer,
            current,
            cleanLatest,
            htmlUrl,
            msg,
            string.IsNullOrWhiteSpace(releaseName) ? $"v{cleanLatest}" : releaseName,
            releaseNotes,
            publishedAt,
            assetName,
            assetUrl,
            assetSize,
            assetSha256);
    }

    /// <summary>
    /// Downloads a GitHub Releases installer asset to <paramref name="destinationDirectory"/>, validates PE MZ header
    /// and SHA-256 digest (fail-closed if digest is supplied and does not match), and returns local installer info.
    /// </summary>
    public static async Task<UpdateDownloadResult> DownloadInstallerAsync(
        UpdateCheckResult release,
        string destinationDirectory,
        IProgress<double>? progress = null,
        CancellationToken ct = default,
        HttpMessageHandler? customHandler = null)
    {
        if (release is null)
            return new(false, "", "", 0, "Missing release metadata.");

        string safeUrl = SanitizeInstallerAssetUrl(release.InstallerDownloadUrl);
        if (string.IsNullOrEmpty(safeUrl))
            return new(false, "", "", 0, "Release does not expose a valid HUDnopy Windows installer asset.");

        if (string.IsNullOrWhiteSpace(destinationDirectory))
            return new(false, "", "", 0, "Destination folder is required.");

        string destDirFull = Path.GetFullPath(destinationDirectory);
        if (JournalEventHelpers.HasReparsePointInPath(destDirFull))
            return new(false, "", "", 0, "Refused to download installer into a symbolic link or reparse point directory.");
        Directory.CreateDirectory(destDirFull);

        string rawFileName = Path.GetFileName(new Uri(safeUrl).AbsolutePath);
        if (string.IsNullOrWhiteSpace(rawFileName) ||
            rawFileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !rawFileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            string safeVer = SanitizeFileNameToken(release.LatestVersion);
            rawFileName = $"HUDnopy-Setup-{safeVer}.exe";
        }

        string destFile = Path.GetFullPath(Path.Combine(destDirFull, rawFileName));
        string dirPrefix = destDirFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!destFile.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase))
            return new(false, "", "", 0, "Resolved destination escapes updates directory.");
        if (JournalEventHelpers.HasReparsePointInPath(destFile))
            return new(false, "", "", 0, "Refused to overwrite a symbolic link or reparse point.");

        string partialFile = $"{destFile}.{Guid.NewGuid():N}.partial";
        TryDeleteFile(partialFile);

        using HttpClient http = customHandler is not null
            ? new HttpClient(customHandler, disposeHandler: false) { Timeout = TimeSpan.FromMinutes(3) }
            : HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromMinutes(3), allowAutoRedirect: false);

        try
        {
            using var resp = await GetWithValidatedRedirectsAsync(http, safeUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return new(false, "", "", 0, $"Installer download HTTP {(int)resp.StatusCode}.");

            long? contentLen = resp.Content.Headers.ContentLength;
            long expectedTotal = contentLen is > 0 ? contentLen.Value : release.InstallerSizeBytes;
            if (contentLen is > MaxInstallerBytes)
                return new(false, "", "", 0, "Installer payload exceeds maximum allowed size (250 MB).");

            long totalRead = 0;
            string computedSha;
            byte[] magicHeader = new byte[2];
            int magicRead = 0;

            await using (var remoteStream = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var fs = new FileStream(partialFile, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            using (var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256))
            {
                byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
                try
                {
                    int read;
                    while ((read = await remoteStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        totalRead += read;
                        if (totalRead > MaxInstallerBytes)
                            throw new InvalidOperationException("Installer download exceeded 250 MB safety cap.");

                        if (magicRead < 2)
                        {
                            int take = Math.Min(2 - magicRead, read);
                            Array.Copy(buffer, 0, magicHeader, magicRead, take);
                            magicRead += take;
                        }

                        sha.AppendData(buffer, 0, read);
                        await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);

                        if (expectedTotal > 0)
                            progress?.Report(Math.Clamp((double)totalRead / expectedTotal, 0.0, 1.0));
                    }
                }
                finally
                {
                    ArrayPool<byte>.Shared.Return(buffer);
                }

                await fs.FlushAsync(ct).ConfigureAwait(false);
                computedSha = Convert.ToHexString(sha.GetHashAndReset());
            }

            if (magicRead < 2 || magicHeader[0] != 0x4D || magicHeader[1] != 0x5A) // PE "MZ" header
            {
                TryDeleteFile(partialFile);
                return new(false, "", "", totalRead, "Downloaded file is not a valid Windows PE executable.");
            }

            if (!string.IsNullOrWhiteSpace(release.InstallerSha256))
            {
                string expectedSha = ExtractSha256Hex(release.InstallerSha256);
                if (string.IsNullOrEmpty(expectedSha))
                {
                    TryDeleteFile(partialFile);
                    return new(false, "", computedSha, totalRead, "Malformed expected SHA-256 digest.");
                }
                if (!string.Equals(expectedSha, computedSha, StringComparison.OrdinalIgnoreCase))
                {
                    TryDeleteFile(partialFile);
                    return new(false, "", computedSha, totalRead,
                        $"SHA-256 verification failed (expected {expectedSha[..12]}…, got {computedSha[..12]}…).");
                }
            }

            File.Move(partialFile, destFile, overwrite: true);
            progress?.Report(1.0);
            return new(true, destFile, computedSha, totalRead, string.Create(CultureInfo.InvariantCulture, $"Verified download ({totalRead:N0} bytes)."));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.ExternalFailure("UpdateCheck", "Installer download failed", ex);
            return new(false, "", "", 0, ex.Message);
        }
        finally
        {
            TryDeleteFile(partialFile);
        }
    }

    private static string SanitizeFileNameToken(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "latest";
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new System.Text.StringBuilder(raw.Length);
        foreach (char ch in raw.Trim())
        {
            if (ch is '/' or '\\' || Array.IndexOf(invalid, ch) >= 0)
                sb.Append('-');
            else
                sb.Append(ch);
        }
        string cleaned = sb.ToString().Trim('.', '-');
        return string.IsNullOrWhiteSpace(cleaned) ? "latest" : cleaned;
    }

    /// <summary>
    /// Launches a verified downloaded installer located strictly within <paramref name="expectedDirectory"/>.
    /// </summary>
    public static (bool Success, string Message) LaunchDownloadedInstaller(
        string installerPath,
        string expectedDirectory,
        bool dryRun = false,
        string? language = null)
    {
        var loc = SettingsTranslations.ForLanguage(string.IsNullOrWhiteSpace(language) ? "en-GB" : language);
        if (string.IsNullOrWhiteSpace(installerPath) || string.IsNullOrWhiteSpace(expectedDirectory))
            return (false, loc["updateInstallerPathEmptyMsg"]);

        string dirFull = Path.GetFullPath(expectedDirectory);
        string dirPrefix = dirFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        string fileFull = Path.GetFullPath(installerPath);

        if (!fileFull.StartsWith(dirPrefix, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetExtension(fileFull), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            return (false, loc["updateInstallerPathRejectedMsg"]);
        }

        if (!File.Exists(fileFull))
            return (false, loc["updateInstallerMissingMsg"]);

        if (dryRun)
            return (true, string.Format(CultureInfo.InvariantCulture, loc["updateInstallerDryRunFmt"], fileFull));

        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = fileFull,
                UseShellExecute = true,
                WorkingDirectory = dirFull
            });
            return (true, string.Format(CultureInfo.InvariantCulture, loc["updateInstallerLaunchedFmt"], Path.GetFileName(fileFull)));
        }
        catch (Exception ex)
        {
            return (false, AppDiagnosticsLogger.SanitizeText(ex.Message));
        }
    }

    private static async Task<HttpResponseMessage> GetWithValidatedRedirectsAsync(
        HttpClient client,
        string startUrl,
        CancellationToken ct)
    {
        Uri currentUri = new(startUrl, UriKind.Absolute);
        for (int hop = 0; hop <= MaxDownloadRedirects; hop++)
        {
            var resp = await client.GetAsync(currentUri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!IsRedirectStatus(resp.StatusCode) || resp.Headers.Location is null)
                return resp;

            Uri nextUri = resp.Headers.Location.IsAbsoluteUri
                ? resp.Headers.Location
                : new Uri(currentUri, resp.Headers.Location);
            resp.Dispose();

            if (!IsAllowedDownloadRedirectHost(nextUri))
                throw new InvalidOperationException($"Blocked redirect to untrusted host '{nextUri.Host}'.");

            currentUri = nextUri;
        }

        throw new InvalidOperationException("Too many installer download redirects.");
    }

    private static bool IsRedirectStatus(HttpStatusCode code) =>
        code is HttpStatusCode.MovedPermanently
            or HttpStatusCode.Found
            or HttpStatusCode.SeeOther
            or HttpStatusCode.TemporaryRedirect
            or HttpStatusCode.PermanentRedirect;

    internal static bool IsAllowedDownloadRedirectHost(Uri uri)
    {
        if (uri is null ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            return false;
        }

        return string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(uri.Host, "objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(uri.Host, "release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    internal static string SanitizeInstallerAssetUrl(string? rawUrl)
    {
        string clean = (rawUrl ?? "").Trim();
        if (!Uri.TryCreate(clean, UriKind.Absolute, out var parsed) ||
            parsed.Scheme != Uri.UriSchemeHttps ||
            !parsed.IsDefaultPort ||
            !string.IsNullOrEmpty(parsed.UserInfo) ||
            !string.IsNullOrEmpty(parsed.Query) ||
            !string.IsNullOrEmpty(parsed.Fragment) ||
            !string.Equals(parsed.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        string path = parsed.AbsolutePath;
        const string prefix = "/AlonsoLP/HUDnopy/releases/download/";
        if (!path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ||
            path.Contains("..", StringComparison.Ordinal) ||
            !path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return "";
        }

        string remainder = path[prefix.Length..];
        int slash = remainder.IndexOf('/');
        if (slash <= 0 || slash >= remainder.Length - 1)
            return "";

        return parsed.AbsoluteUri;
    }

    private static int ScoreInstallerAssetName(string name)
    {
        if (!name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return -1;
        if (!name.Contains("HUDnopy", StringComparison.OrdinalIgnoreCase))
            return 0;
        if (name.Contains("Setup", StringComparison.OrdinalIgnoreCase))
            return 2;
        return 1;
    }

    internal static string ExtractSha256Hex(string? raw)
    {
        string clean = (raw ?? "").Trim();
        if (clean.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            clean = clean["sha256:".Length..].Trim();

        if (clean.Length != 64)
            return "";

        foreach (char c in clean)
        {
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex)
                return "";
        }
        return clean.ToUpperInvariant();
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch { }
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
