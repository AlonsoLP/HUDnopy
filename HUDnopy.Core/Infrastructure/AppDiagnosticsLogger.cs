// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Infrastructure/AppDiagnosticsLogger.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Zero-dependency, thread-safe daily rolling diagnostic logger with
//              secret redaction, in-memory breadcrumbs ring buffer, error-storm
//              deduplication, HResult/AggregateException flattening, 7-day
//              retention, and 1-click sanitized Support ZIP bundling.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Immutable snapshot of a recent diagnostic warning or error recorded during the session.
/// </summary>
public sealed record DiagnosticIssueEntry(
    string TimestampUtc,
    string Level,
    string Category,
    string Message,
    string Details,
    Exception? ExceptionObject,
    int Occurrences = 1);

/// <summary>
/// Thread-safe, zero-dependency daily rolling diagnostic logger with secret redaction,
/// in-memory breadcrumbs, storm deduplication, and sanitized Support ZIP export.
/// </summary>
public static partial class AppDiagnosticsLogger
{
    private const long MaxFileSizeBytes = 5 * 1024 * 1024; // 5 MB safety cap per log part
    private const int MaxDailyLogParts = 3;
    private const int RetentionDays = 7;
    private const int MaxBreadcrumbs = 40;
    private const int MaxRecentIssues = 50;
    private const int MaxDedupEntries = 16;
    private static readonly TimeSpan DedupWindow = TimeSpan.FromSeconds(10);
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly string? CachedUserName = !string.IsNullOrWhiteSpace(Environment.UserName) && Environment.UserName.Length >= 3
        ? Environment.UserName
        : null;
    private static readonly string? UserBackslashDouble = CachedUserName is not null ? $"\\\\{CachedUserName}\\\\" : null;
    private static readonly string? UserBackslashSingle = CachedUserName is not null ? $"\\{CachedUserName}\\" : null;
    private static readonly string? UserSlash = CachedUserName is not null ? $"/{CachedUserName}/" : null;
    private static readonly string? EscapedUserSlash = CachedUserName is not null &&
        !string.Equals(Uri.EscapeDataString(CachedUserName), CachedUserName, StringComparison.OrdinalIgnoreCase)
            ? $"/{Uri.EscapeDataString(CachedUserName)}/"
            : null;
    private static readonly Regex? HostNameRegex = !string.IsNullOrWhiteSpace(Environment.MachineName) && Environment.MachineName.Length >= 3
        ? new Regex(
            $"(?<![A-Za-z0-9]){Regex.Escape(Environment.MachineName)}(?![A-Za-z0-9])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled)
        : null;

    private static readonly Lock MemoryLock = new();
    private static readonly Lock FileIoLock = new();
    private static readonly Queue<string> Breadcrumbs = new(MaxBreadcrumbs);
    private static readonly List<DiagnosticIssueEntry> RecentIssues = new(MaxRecentIssues);
    private static readonly Dictionary<string, (DateTimeOffset LastSeenUtc, int LastIssueIndex)> RecentDedupKeys = new(StringComparer.Ordinal);
    private static readonly Queue<(string Key, DateTimeOffset EnqueuedUtc)> RecentDedupOrder = new();
    private static Exception? _lastRecordedException;
    private static string _lastRecordedExceptionSource = "HUDnopy";
    private static DateOnly _lastPrunedDayUtc = DateOnly.MinValue;
    private static string _lastCreatedDirectory = "";
    private static int _suppressedDuplicates;
    private static int _processHandlersRegistered;
    private static string _registeredProcessName = "HUDnopy";
    private static Action<Exception, string, bool>? _onUnhandledProcessException;

    /// <summary>
    /// Returns <see langword="true"/> when <paramref name="ex"/> (or any inner exception) represents
    /// corrupted process state that should not be swallowed by recovery handlers.
    /// </summary>
    public static bool IsCorruptedStateException(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is OutOfMemoryException or StackOverflowException or AccessViolationException)
                return true;
            if (cur is AggregateException agg)
            {
                foreach (var inner in agg.InnerExceptions)
                {
                    if (IsCorruptedStateException(inner))
                        return true;
                }
                return false;
            }
        }
        return false;
    }

    /// <summary>
    /// Executes a <see cref="Timer"/> callback safely so recoverable exceptions are logged instead of
    /// terminating the process on the thread pool.
    /// </summary>
    public static void RunSafeTimerCallback(string category, string operation, Action callback)
    {
        try
        {
            callback();
        }
        catch (ObjectDisposedException)
        {
            // Normal shutdown race.
        }
        catch (Exception ex) when (!IsCorruptedStateException(ex))
        {
            Error(category, $"{operation} failed.", ex);
        }
    }

    /// <summary>
    /// Registers process-wide <see cref="AppDomain.UnhandledException"/> and
    /// <see cref="TaskScheduler.UnobservedTaskException"/> handlers once per process.
    /// </summary>
    public static void RegisterProcessExceptionHandlers(
        string processName,
        Action<Exception, string, bool>? onUnhandledException = null)
    {
        Volatile.Write(ref _registeredProcessName, string.IsNullOrWhiteSpace(processName) ? "HUDnopy" : processName);
        Volatile.Write(ref _onUnhandledProcessException, onUnhandledException);
        if (Interlocked.CompareExchange(ref _processHandlersRegistered, 1, 0) != 0)
            return;

        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var ex = args.ExceptionObject as Exception ?? new Exception(args.ExceptionObject?.ToString() ?? "Unknown fatal error");
            string proc = Volatile.Read(ref _registeredProcessName);
            string source = $"{proc}.AppDomain(Terminating={args.IsTerminating})";
            Error(source, "Unhandled process exception.", ex);
            var callback = Volatile.Read(ref _onUnhandledProcessException);
            if (callback is not null)
            {
                try { callback(ex, source, args.IsTerminating); } catch { }
            }
        };

        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            Error("TaskScheduler", "Unobserved background task exception.", args.Exception);
            args.SetObserved();
        };
    }

    /// <summary>
    /// Optional provider returning a privacy-safe one-line technical telemetry state summary
    /// (zero commander names, star systems, coordinates, or secrets).
    /// </summary>
    public static Func<string>? TechnicalStateSnapshotProvider { get; set; }

    /// <summary>
    /// Raised whenever a new WARN or ERROR diagnostic issue is recorded.
    /// </summary>
    public static event Action? RecentIssuesChanged;

    [GeneratedRegex(@"(""(?:[A-Za-z0-9_-]*(?:api[_-]?key|token|webhook[_-]?url|secret[_-]?key|rcc[_-]?key)|commander[_-]?name|password|secret|hudnopy-session|session[_-]?code|code[_-]?verifier)""\s*:\s*"")([^""\r\n]+)("")", RegexOptions.IgnoreCase)]
    private static partial Regex JsonQuotedSecretRegex();

    [GeneratedRegex(@"((?:(?<![A-Za-z0-9_])(?:[A-Za-z0-9_-]*(?:secret[_-]?key|api[_-]?key|token)|commander[_-]?name|password|secret|hudnopy-session|session[_-]?code|code[_-]?verifier)|(?<=[?&])(?:code|key)|(?:^|[\s&;,{""'])key)""?\s*[=:]\s*""?)([^\s&;""',}]+)", RegexOptions.IgnoreCase)]
    private static partial Regex QueryOrKeyValueSecretRegex();

    [GeneratedRegex(@"\b(?:sk-(?:proj-|live-|test-)?[A-Za-z0-9_-]{20,}|AIza[0-9A-Za-z_-]{30,}|gsk_[A-Za-z0-9_-]{20,})\b")]
    private static partial Regex KnownProviderApiKeyRegex();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\b")]
    private static partial Regex StandaloneJwtRegex();

    [GeneratedRegex(@"(Bearer\s+)([A-Za-z0-9\-._~+/]+=*)", RegexOptions.IgnoreCase)]
    private static partial Regex BearerTokenRegex();

    [GeneratedRegex(@"(\bBasic\s+)([A-Za-z0-9+/=]{8,})", RegexOptions.IgnoreCase)]
    private static partial Regex BasicAuthRegex();

    [GeneratedRegex(@"(https?://)([^/\s:@]+:[^/\s@]+)(@)", RegexOptions.IgnoreCase)]
    private static partial Regex UrlUserInfoRegex();

    [GeneratedRegex(@"\b(dpapi|enc:v1):[A-Za-z0-9+/=]{16,}", RegexOptions.IgnoreCase)]
    private static partial Regex DpapiBlobRegex();

    [GeneratedRegex(@"(https?://(?:ptb\.|canary\.)?discord(?:app)?\.com/api(?:/v\d+)?/webhooks/\d+/)([^\s""']+)", RegexOptions.IgnoreCase)]
    private static partial Regex DiscordWebhookRegex();

    [GeneratedRegex(@"\b(?:bot\d{5,15}:[A-Za-z0-9_-]{20,}|\d{7,15}:AA[A-Za-z0-9_-]{25,})(?=$|[^A-Za-z0-9_-])", RegexOptions.IgnoreCase)]
    private static partial Regex TelegramBotTokenRegex();

    [GeneratedRegex(@"([?&](?:code|key|api_key|token)|rcc[-_]?key)\s*[=:]\s*([^\s&;""',}]+)", RegexOptions.IgnoreCase)]
    private static partial Regex RccOrQueryKeyRegex();

    [GeneratedRegex(@"([A-Za-z]:[\\/]+Users[\\/]+)(?:[^\\/\r\n""':=]{1,64}?(?=[\\/])|[^\\/\s""']+)", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsUserPathRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9./-])(/(?:home|Users)/)([^/\s""'=:]{1,64})")]
    private static partial Regex UnixUserPathRegex();

    /// <summary>
    /// Root directory where daily diagnostic logs are written.
    /// </summary>
    public static string LogsDirectory
    {
        get
        {
            lock (MemoryLock)
                return field;
        }
        internal set
        {
            lock (MemoryLock)
            {
                field = value;
                RecentDedupKeys.Clear();
                RecentDedupOrder.Clear();
                _suppressedDuplicates = 0;
            }
            lock (FileIoLock)
            {
                _lastPrunedDayUtc = DateOnly.MinValue;
                _lastCreatedDirectory = "";
            }
        }
    } = HttpClientHeaderDefaults.GetLocalDataPath("logs");

    /// <summary>
    /// Full path to today's UTC rolling diagnostic log file.
    /// </summary>
    public static string CurrentLogFilePath =>
        Path.Combine(LogsDirectory, $"hudnopy-{DateTimeOffset.UtcNow:yyyy-MM-dd}.log");

    /// <summary>
    /// Records a lightweight in-memory breadcrumb (zero disk I/O) dumped automatically on errors/crashes.
    /// </summary>
    public static void RecordBreadcrumb(string category, string detail)
    {
        if (string.IsNullOrWhiteSpace(detail))
            return;

        string entry = $"{DateTimeOffset.UtcNow:HH:mm:ss.fff}Z [{category}] {RedactSecrets(detail)}";
        lock (MemoryLock)
        {
            if (Breadcrumbs.Count >= MaxBreadcrumbs)
                Breadcrumbs.Dequeue();
            Breadcrumbs.Enqueue(entry);
        }
    }

    /// <summary>
    /// Redacts API keys, Bearer tokens, passwords, Discord webhook secrets, and Windows username paths before writing logs to disk.
    /// </summary>
    public static string SanitizeText(string? text) => RedactSecrets(text);

    internal static string RedactSecrets(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        string redacted = text;
        if (redacted.Contains("webhooks/", StringComparison.OrdinalIgnoreCase))
            redacted = DiscordWebhookRegex().Replace(redacted, "$1[REMOVED]");
        if (redacted.Contains(':'))
            redacted = TelegramBotTokenRegex().Replace(redacted, "bot[REDACTED]");
        if (redacted.Contains('@') && redacted.Contains("://", StringComparison.Ordinal))
            redacted = UrlUserInfoRegex().Replace(redacted, "$1[REMOVED]$3");
        if (redacted.Contains("Bearer", StringComparison.OrdinalIgnoreCase))
            redacted = BearerTokenRegex().Replace(redacted, "$1[REMOVED]");
        if (redacted.Contains("Basic", StringComparison.OrdinalIgnoreCase))
            redacted = BasicAuthRegex().Replace(redacted, "$1[REMOVED]");
        if (redacted.Contains("dpapi:", StringComparison.OrdinalIgnoreCase) || redacted.Contains("enc:v1:", StringComparison.OrdinalIgnoreCase))
            redacted = DpapiBlobRegex().Replace(redacted, "$1:[REMOVED]");
        if (redacted.Contains("eyJ", StringComparison.Ordinal))
            redacted = StandaloneJwtRegex().Replace(redacted, "[REMOVED_JWT]");
        if (redacted.Contains('"') && redacted.Contains(':'))
            redacted = JsonQuotedSecretRegex().Replace(redacted, "$1[REMOVED]$3");
        if (redacted.Contains('=') || redacted.Contains(':'))
        {
            redacted = QueryOrKeyValueSecretRegex().Replace(redacted, "$1[REMOVED]");
            redacted = RccOrQueryKeyRegex().Replace(redacted, "$1=[REMOVED]");
        }
        if (redacted.Contains("sk-", StringComparison.Ordinal) || redacted.Contains("AIza", StringComparison.Ordinal) || redacted.Contains("gsk_", StringComparison.Ordinal))
            redacted = KnownProviderApiKeyRegex().Replace(redacted, "[REMOVED]");
        if (CachedUserName is not null)
        {
            redacted = redacted
                .Replace(UserBackslashDouble!, "\\\\[USER]\\\\", StringComparison.OrdinalIgnoreCase)
                .Replace(UserBackslashSingle!, "\\[USER]\\", StringComparison.OrdinalIgnoreCase)
                .Replace(UserSlash!, "/[USER]/", StringComparison.OrdinalIgnoreCase);
            if (EscapedUserSlash is not null)
                redacted = redacted.Replace(EscapedUserSlash, "/[USER]/", StringComparison.OrdinalIgnoreCase);
        }
        if (redacted.Contains("Users", StringComparison.OrdinalIgnoreCase) && redacted.Contains(':'))
            redacted = WindowsUserPathRegex().Replace(redacted, "$1[USER]");
        if (redacted.Contains("/home/", StringComparison.Ordinal) || redacted.Contains("/Users/", StringComparison.Ordinal))
            redacted = UnixUserPathRegex().Replace(redacted, "$1[USER]");
        if (HostNameRegex is not null && redacted.Contains(Environment.MachineName, StringComparison.OrdinalIgnoreCase))
            redacted = HostNameRegex.Replace(redacted, "[HOST]");
        return redacted;
    }

    /// <summary>
    /// Builds a privacy-safe Markdown crash report suitable for the Crash Dialog, Support ZIP, and GitHub Issues.
    /// </summary>
    public static string BuildSanitizedCrashReport(Exception ex, string source, AppConfig? cfg = null)
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine($"### HUDnopy Crash Report ({source})");
        sb.AppendLine($"- **Version:** v{HttpClientHeaderDefaults.ProductVersion}");
        sb.AppendLine($"- **Runtime:** {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"- **OS:** {Environment.OSVersion} ({RuntimeInformation.ProcessArchitecture})");
        if (cfg is not null)
            sb.AppendLine($"- **Language / Scale:** {cfg.InterfaceLanguage} / {cfg.DesktopFontScalePercent}%");
        string techState = TryGetTechnicalStateSnapshot();
        if (!string.IsNullOrWhiteSpace(techState))
            sb.AppendLine($"- **Telemetry State:** {techState}");
        sb.AppendLine($"- **UTC:** {DateTimeOffset.UtcNow:yyyy-MM-dd HH:mm:ss}Z");
        sb.AppendLine();
        sb.AppendLine("```text");
        sb.AppendLine(RedactSecrets(ex.ToString()));
        sb.AppendLine("```");
        return sb.ToString();
    }

    /// <summary>
    /// Builds a pre-filled GitHub New Issue URL containing the sanitized crash report (safe for URL length limits).
    /// </summary>
    public static string BuildGitHubIssueUrl(Exception ex, string source, AppConfig? cfg = null)
    {
        string title = $"[Crash] {ex.GetType().Name}: {RedactSecrets(ex.Message)}";
        if (title.Length > 120)
            title = title[..117] + "...";

        string report = BuildSanitizedCrashReport(ex, source, cfg);
        string body = report + "\n> _Attach the exported `HUDnopy-Support-*.zip` file here if available._\n";
        if (body.Length > 3500)
            body = body[..3480] + "\n...```\n";

        string escTitle = Uri.EscapeDataString(title);
        string escBody = Uri.EscapeDataString(body);
        const int maxEscapedBodyLen = 6500;
        while (escBody.Length > maxEscapedBodyLen && body.Length > 200)
        {
            body = body[..Math.Max(200, (int)(body.Length * 0.75))] + "\n...```\n";
            escBody = Uri.EscapeDataString(body);
        }

        return $"https://github.com/AlonsoLP/HUDnopy/issues/new?labels=bug&title={escTitle}&body={escBody}";
    }

    /// <summary>
    /// Writes a privacy-safe environment and opt-in feature summary banner at application startup.
    /// </summary>
    public static void LogStartupBanner(AppConfig cfg)
    {
        Info("Startup", BuildEnvironmentSummary(cfg));
    }

    /// <summary>
    /// Exports a sanitized Support ZIP archive containing environment metadata, recent breadcrumbs,
    /// a redacted copy of AppConfig, and the last 3 days of rolling diagnostic logs.
    /// </summary>
    public static string ExportSupportBundle(AppConfig cfg, string? outputZipPath = null, string? crashReportText = null)
    {
        string targetZip = string.IsNullOrWhiteSpace(outputZipPath)
            ? Path.Combine(LogsDirectory, $"HUDnopy-Support-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss}.zip")
            : outputZipPath;

        string fullTargetZip = Path.GetFullPath(targetZip);
        if (JournalEventHelpers.HasReparsePointInPath(fullTargetZip))
            throw new IOException($"Refusing to export support bundle through a symbolic link or reparse point '{fullTargetZip}'.");
        string? parentDir = Path.GetDirectoryName(fullTargetZip);
        if (!string.IsNullOrEmpty(parentDir))
            Directory.CreateDirectory(parentDir);

        string[] crumbsSnapshot;
        lock (MemoryLock)
            crumbsSnapshot = [.. Breadcrumbs];

        string envSummary;
        List<DeckTabDefinition> deckSnapshot;
        object technicalConfig;
        lock (ConfigService.StateSyncRoot)
        {
            envSummary = BuildEnvironmentSummary(cfg);
            deckSnapshot = DeckLayoutService.SnapshotDeckTabs(cfg);
            technicalConfig = new
            {
                cfg.InterfaceLanguage,
                cfg.WebServerPort,
                cfg.AutoStartWebServer,
                cfg.WebAccessMode,
                HasVpnInterfaceSelected = !string.IsNullOrWhiteSpace(cfg.WebVpnInterfaceId),
                cfg.DesktopFontScalePercent,
                cfg.StartMinimizedToTray,
                cfg.NavigationMenuPosition,
                cfg.FocusGameWindowOnInput,
                cfg.HideUnassignedBindings,
                cfg.HideNavigationMenuText,
                cfg.SpeechEngine,
                cfg.PiperVoiceId,
                cfg.SpeechRate,
                cfg.SpeechQueueMode,
                cfg.AlertSoundVolumePercent,
                cfg.CaptureUnhandledEvents,
                cfg.EnableSpanshSystemData,
                cfg.EnableEddnUpload,
                cfg.EnableEdsmSync,
                HasEdsmCredentials = !string.IsNullOrWhiteSpace(cfg.EdsmApiKey),
                cfg.EnableInaraSync,
                HasInaraCredentials = !string.IsNullOrWhiteSpace(cfg.InaraApiKey),
                cfg.EnableFrontierCapi,
                HasFrontierClientId = !string.IsNullOrWhiteSpace(HUDnopy.Services.FrontierCapiService.DefaultClientId),
                cfg.EnableEliteBgsWatchlist,
                cfg.EnableArdentMarketApi,
                cfg.EnableEdastroDssa,
                cfg.EnableCanonnUpload,
                cfg.EnableDiscord,
                HasDiscordWebhook = !string.IsNullOrWhiteSpace(cfg.DiscordWebhookUrl),
                cfg.EnableAiCopilot,
                cfg.AiActiveProvider,
                cfg.AiOllamaModel,
                cfg.AiGeminiModel,
                cfg.AiOpenAiModel,
                cfg.AiPersonality,
                cfg.AiVerbosity,
                cfg.AiThinkingMode,
                cfg.AiSpeakReplies,
                cfg.AiAllowActions,
                cfg.AiDynamicEvents,
                cfg.AiRequireWakeWord,
                cfg.AiVoiceMacrosEnabled,
                cfg.AiSttEngine,
                cfg.WhisperModelId,
                cfg.WhisperUseGpuVulkan,
                cfg.UseCustomDeckLayout,
                CustomDeckTabCount = deckSnapshot.Count,
                DeckFavoritesCount = deckSnapshot.Sum(static t => t.Buttons?.Count(static b => b.IsFavorite) ?? 0),
                cfg.RadioAutoDuckEnabled,
                cfg.RadioAutoContextEnabled,
                cfg.RadioVolumePercent,
                cfg.OverlayClickThrough,
                cfg.OverlayOpacity,
                cfg.EnableHardwareApi,
                cfg.EnableHardwareActions,
                cfg.EnableMcpServer,
                cfg.EnableMcpWriteTools,
                cfg.EnablePrometheusMetrics,
                cfg.EnableAutoUpdateCheck,
                cfg.HasCompletedFirstRunWizard
            };
        }

        string tempZip = $"{fullTargetZip}.{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
        try
        {
            using (var archive = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {

        // 1. Environment & recent breadcrumbs
        var envSb = new StringBuilder();
        envSb.AppendLine(envSummary);
        string techState = TryGetTechnicalStateSnapshot();
        if (!string.IsNullOrWhiteSpace(techState))
            envSb.AppendLine($"TelemetryState: {techState}");
        envSb.AppendLine($"WorkingSetMB: {Environment.WorkingSet / (1024 * 1024)}");
        envSb.AppendLine($"ProcessorCount: {Environment.ProcessorCount}");
        envSb.AppendLine($"ExportedUtc: {DateTimeOffset.UtcNow:O}");
        envSb.AppendLine();
        envSb.AppendLine("=== Recent Breadcrumbs ===");
        if (crumbsSnapshot.Length == 0)
            envSb.AppendLine("(none)");
        else
            foreach (string c in crumbsSnapshot)
                envSb.AppendLine(c);
        WriteZipTextEntry(archive, "environment.txt", envSb.ToString());
        if (!string.IsNullOrWhiteSpace(crashReportText))
            WriteZipTextEntry(archive, "crash-report.txt", RedactSecrets(crashReportText));

        // 2. Strict allowlist technical config snapshot (zero API keys, tokens, commander names, notes, memories, bookmarks, or personal paths)
        string safeCfg = JsonSerializer.Serialize(technicalConfig, HttpClientHeaderDefaults.IndentedJsonOptions);
        WriteZipTextEntry(archive, "config.sanitized.json", safeCfg);

        // 3. Up to 3 most recent daily rolling log files (re-sanitized on export for defense-in-depth)
        var logsDirInfo = new DirectoryInfo(LogsDirectory);
        if (logsDirInfo.Exists && !JournalEventHelpers.HasReparsePointInPath(LogsDirectory))
        {
            var recentLogs = logsDirInfo
                .EnumerateFiles("hudnopy-*.log")
                .Where(static f => !JournalEventHelpers.HasReparsePointInPath(f.FullName))
                .OrderByDescending(static f => f.LastWriteTimeUtc)
                .Take(3);
            foreach (var logFile in recentLogs)
            {
                try
                {
                    using var fs = new FileStream(logFile.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    if (fs.Length > MaxFileSizeBytes)
                        fs.Seek(-MaxFileSizeBytes, SeekOrigin.End);
                    using var sr = new StreamReader(fs, Encoding.UTF8);
                    WriteZipTextEntry(archive, $"logs/{logFile.Name}", RedactSecrets(sr.ReadToEnd()));
                }
                catch
                {
                    // Skip locked/unreadable log file
                }
            }
        }
            }

            File.Move(tempZip, fullTargetZip, overwrite: true);
            return targetZip;
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); } catch { }
        }
    }

    private static string BuildEnvironmentSummary(AppConfig cfg) =>
        $"HUDnopy v{HttpClientHeaderDefaults.ProductVersion} | {RuntimeInformation.FrameworkDescription} | " +
        $"OS={Environment.OSVersion} ({RuntimeInformation.ProcessArchitecture}) | Lang={cfg.InterfaceLanguage} | " +
        $"Web={cfg.AutoStartWebServer}({cfg.WebAccessMode}:{cfg.WebServerPort}) | " +
        $"OptIn[Spansh={cfg.EnableSpanshSystemData},EDDN={cfg.EnableEddnUpload},EDSM={cfg.EnableEdsmSync}," +
        $"Inara={cfg.EnableInaraSync},cAPI={cfg.EnableFrontierCapi},BGS={cfg.EnableEliteBgsWatchlist}," +
        $"Ardent={cfg.EnableArdentMarketApi},DSSA={cfg.EnableEdastroDssa},Canonn={cfg.EnableCanonnUpload}," +
        $"Discord={cfg.EnableDiscord},AI={cfg.EnableAiCopilot}({cfg.AiActiveProvider})]";

    private static void WriteZipTextEntry(ZipArchive archive, string entryName, string content)
    {
        var entry = archive.CreateEntry(entryName, CompressionLevel.Optimal);
        using var sw = new StreamWriter(entry.Open(), Utf8NoBom);
        sw.Write(content);
    }

    /// <summary>
    /// Logs an informational message to the daily diagnostic log file.
    /// </summary>
    public static void Info(string category, string message) => Write("INFO", category, message, null);

    /// <summary>
    /// Logs a warning message to the daily diagnostic log file.
    /// </summary>
    public static void Warn(string category, string message) => Write("WARN", category, message, null);

    /// <summary>
    /// Logs an external API/network failure: transient HTTP, DNS, socket, and timeout exceptions are
    /// recorded at INFO level (preserving them in the daily log without falsely incrementing the bug badge),
    /// while unexpected parse or logic errors are recorded at WARN level.
    /// </summary>
    public static void ExternalFailure(string category, string message, Exception ex)
    {
        if (IsTransientNetworkException(ex))
            Info(category, $"{message}: {ex.Message}");
        else
            Warn(category, $"{message}: {ex.Message}");
    }

    private static bool IsTransientNetworkException(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is System.Net.Http.HttpRequestException or TaskCanceledException or TimeoutException or System.Net.Sockets.SocketException)
                return true;
        }
        return false;
    }

    /// <summary>
    /// Logs an error and optional exception stack trace (with HResult, flattened inner exceptions, and recent breadcrumbs).
    /// </summary>
    public static void Error(string category, string message, Exception? ex = null) => Write("ERROR", category, message, ex);

    /// <summary>
    /// Returns a newest-first snapshot of recent diagnostic warnings and errors recorded in the current session.
    /// </summary>
    public static IReadOnlyList<DiagnosticIssueEntry> GetRecentIssuesSnapshot()
    {
        lock (MemoryLock)
        {
            var copy = new List<DiagnosticIssueEntry>(RecentIssues.Count);
            for (int i = RecentIssues.Count - 1; i >= 0; i--)
                copy.Add(RecentIssues[i]);
            return copy;
        }
    }

    /// <summary>
    /// Returns the most recent recorded exception (or a synthetic summary exception from the latest diagnostic issue) for bug reporting.
    /// </summary>
    public static (Exception Exception, string Source) GetLastReportableException()
    {
        lock (MemoryLock)
        {
            if (_lastRecordedException is not null)
                return (_lastRecordedException, _lastRecordedExceptionSource);

            if (RecentIssues.Count > 0)
            {
                var latest = RecentIssues[^1];
                return (latest.ExceptionObject ?? new InvalidOperationException($"[{latest.Level}] {latest.Category}: {latest.Message}"), latest.Category);
            }

            return (new InvalidOperationException("User-initiated diagnostic report (no fatal crash occurred during session)."), "Diagnostics.ManualReport");
        }
    }

    private static string TryGetTechnicalStateSnapshot()
    {
        try
        {
            return RedactSecrets(TechnicalStateSnapshotProvider?.Invoke() ?? "");
        }
        catch
        {
            return "";
        }
    }

    /// <summary>
    /// Clears the in-memory recent diagnostic issues list.
    /// </summary>
    public static void ClearRecentIssues()
    {
        lock (MemoryLock)
        {
            RecentIssues.Clear();
            _lastRecordedException = null;
            RecentDedupKeys.Clear();
            RecentDedupOrder.Clear();
            _suppressedDuplicates = 0;
        }
        RaiseRecentIssuesChanged();
    }

    private static void RaiseRecentIssuesChanged()
    {
        foreach (var handler in Delegate.EnumerateInvocationList(RecentIssuesChanged))
        {
            try { handler(); } catch { }
        }
    }

    private static void Write(string level, string category, string message, Exception? ex)
    {
        bool notifyIssuesChanged = false;
        try
        {
            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;
            DateOnly todayUtc = DateOnly.FromDateTime(nowUtc.UtcDateTime);
            string dir = LogsDirectory;
            string cleanMessage = RedactSecrets(message);
            string cleanExMessage = ex is not null ? RedactSecrets(ex.Message) : "";
            string dedupKey = $"{level}|{category}|{cleanMessage}|{ex?.GetType().FullName}|{cleanExMessage}";

            StringBuilder sb;
            lock (MemoryLock)
            {
                if (RecentDedupKeys.TryGetValue(dedupKey, out var seen) && (nowUtc - seen.LastSeenUtc) < DedupWindow)
                {
                    _suppressedDuplicates++;
                    if (level is "WARN" or "ERROR" &&
                        seen.LastIssueIndex >= 0 &&
                        seen.LastIssueIndex < RecentIssues.Count)
                    {
                        var prevIssue = RecentIssues[seen.LastIssueIndex];
                        int nextOccurrences = prevIssue.Occurrences + 1;
                        RecentIssues[seen.LastIssueIndex] = prevIssue with
                        {
                            TimestampUtc = nowUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                            Message = $"{cleanMessage} (×{nextOccurrences})",
                            Occurrences = nextOccurrences
                        };
                        notifyIssuesChanged = true;
                    }
                    goto NotifyIfNeeded;
                }

                sb = new StringBuilder(256);
                if (_suppressedDuplicates > 0)
                {
                    sb.Append(nowUtc.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
                      .Append("Z [INFO] [Diagnostics] Suppressed ")
                      .Append(_suppressedDuplicates)
                      .AppendLine(" identical repeated log message(s) in the last 10s.");
                    _suppressedDuplicates = 0;
                }

                sb.Append(nowUtc.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
                  .Append("Z [").Append(level).Append("] [T").Append(Environment.CurrentManagedThreadId)
                  .Append("] [").Append(category).Append("] ")
                  .AppendLine(cleanMessage);

                if (ex is not null)
                    AppendExceptionDetails(sb, ex);

                if (level == "ERROR" && Breadcrumbs.Count > 0)
                {
                    sb.AppendLine("  Recent breadcrumbs:");
                    foreach (string crumb in Breadcrumbs)
                        sb.Append("    ").AppendLine(crumb);
                }

                int recordedIdx = -1;
                if (level is "WARN" or "ERROR")
                {
                    if (ex is not null)
                    {
                        _lastRecordedException = ex;
                        _lastRecordedExceptionSource = category;
                    }
                    if (RecentIssues.Count >= MaxRecentIssues)
                    {
                        RecentIssues.RemoveAt(0);
                        // Keep tracked indices aligned with shifted list
                        foreach (string k in RecentDedupKeys.Keys.ToList())
                        {
                            var entry = RecentDedupKeys[k];
                            RecentDedupKeys[k] = (entry.LastSeenUtc, Math.Max(-1, entry.LastIssueIndex - 1));
                        }
                    }
                    RecentIssues.Add(new DiagnosticIssueEntry(
                        nowUtc.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture),
                        level,
                        category,
                        cleanMessage,
                        sb.ToString().Trim(),
                        ex,
                        Occurrences: 1));
                    recordedIdx = RecentIssues.Count - 1;
                    notifyIssuesChanged = true;
                }

                RecentDedupKeys[dedupKey] = (nowUtc, recordedIdx);
                RecentDedupOrder.Enqueue((dedupKey, nowUtc));
                while (RecentDedupOrder.Count > MaxDedupEntries || RecentDedupKeys.Count > MaxDedupEntries)
                {
                    if (RecentDedupOrder.Count == 0)
                        break;
                    var (oldestKey, enqueuedUtc) = RecentDedupOrder.Dequeue();
                    if (RecentDedupKeys.TryGetValue(oldestKey, out var val) &&
                        (val.LastSeenUtc == enqueuedUtc || (nowUtc - val.LastSeenUtc) >= DedupWindow || RecentDedupKeys.Count > MaxDedupEntries))
                    {
                        RecentDedupKeys.Remove(oldestKey);
                    }
                }
            }

            byte[] logBytes = Utf8NoBom.GetBytes(sb.ToString());
            lock (FileIoLock)
            {
                if (JournalEventHelpers.HasReparsePointInPath(dir))
                    return;

                if (!string.Equals(dir, _lastCreatedDirectory, StringComparison.OrdinalIgnoreCase))
                {
                    Directory.CreateDirectory(dir);
                    _lastCreatedDirectory = dir;
                }

                if (todayUtc != _lastPrunedDayUtc)
                {
                    PruneOldLogs(dir, todayUtc);
                    _lastPrunedDayUtc = todayUtc;
                }

                WriteBoundedLogBytes(dir, todayUtc, logBytes);
            }
        }
        catch (Exception logEx)
        {
            Trace.TraceError($"AppDiagnosticsLogger failed: {logEx.Message}");
        }

    NotifyIfNeeded:
        if (notifyIssuesChanged)
            RaiseRecentIssuesChanged();
    }

    private static void WriteBoundedLogBytes(string dir, DateOnly todayUtc, byte[] logBytes)
    {
        for (int part = 0; part < MaxDailyLogParts; part++)
        {
            string suffix = part == 0 ? "" : $".part{part}";
            string candidate = Path.Combine(dir, $"hudnopy-{todayUtc:yyyy-MM-dd}{suffix}.log");
            if (JournalEventHelpers.HasReparsePointInPath(candidate))
                continue;
            using var fs = new FileStream(candidate, FileMode.OpenOrCreate, FileAccess.Write, FileShare.ReadWrite);
            if (fs.Length >= MaxFileSizeBytes)
                continue;
            fs.Seek(0, SeekOrigin.End);
            fs.Write(logBytes, 0, logBytes.Length);
            fs.Flush();
            return;
        }
    }

    private static void AppendExceptionDetails(StringBuilder sb, Exception ex)
    {
        if (ex is AggregateException agg)
        {
            var flat = agg.Flatten();
            sb.Append("  AggregateException (").Append(flat.InnerExceptions.Count).AppendLine(" inner):");
            for (int i = 0; i < flat.InnerExceptions.Count; i++)
                AppendSingleException(sb, flat.InnerExceptions[i], i + 1);
            return;
        }

        AppendSingleException(sb, ex, 0);
    }

    private static void AppendSingleException(StringBuilder sb, Exception ex, int index)
    {
        Exception? cur = ex;
        int depth = 0;
        while (cur is not null && depth < 6)
        {
            string prefix = depth == 0 && index > 0 ? $"  [#{index}] " : new string(' ', 2 + depth * 2);
            sb.Append(prefix)
              .Append(cur.GetType().FullName)
              .Append(" (HResult=0x").Append(cur.HResult.ToString("X8", CultureInfo.InvariantCulture)).Append("): ")
              .AppendLine(RedactSecrets(cur.Message));
            if (!string.IsNullOrWhiteSpace(cur.StackTrace))
                sb.AppendLine(RedactSecrets(cur.StackTrace));
            cur = cur.InnerException;
            depth++;
        }
    }

    private static void PruneOldLogs(string dir, DateOnly todayUtc)
    {
        try
        {
            DateOnly cutoff = todayUtc.AddDays(-RetentionDays);
            foreach (string path in Directory.EnumerateFiles(dir, "hudnopy-*.log"))
            {
                string fileName = Path.GetFileNameWithoutExtension(path);
                if (fileName.Length >= "hudnopy-yyyy-MM-dd".Length &&
                    fileName.StartsWith("hudnopy-", StringComparison.OrdinalIgnoreCase) &&
                    DateOnly.TryParseExact(fileName.AsSpan(8, 10), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var fileDay) &&
                    fileDay < cutoff)
                {
                    try { File.Delete(path); } catch { }
                }
            }
        }
        catch
        {
            // Ignore cleanup errors
        }
    }
}
