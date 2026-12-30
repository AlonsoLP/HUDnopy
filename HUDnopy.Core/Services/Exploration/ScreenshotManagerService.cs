// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Exploration/ScreenshotManagerService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in automatic Elite Dangerous BMP screenshot converter, renamer,
//              metadata embedder, and optional Discord publisher driven by Journal events.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Services.Integrations;

namespace HUDnopy.Services;

/// <summary>
/// Watches live Journal <c>Screenshot</c> events (strictly opt-in) to convert heavy BMP captures into
/// PNG or JPEG files named with system, body, and surface coordinates.
/// </summary>
public sealed class ScreenshotManagerService : IDisposable
{
    private const int MaxRecentItems = 20;
    private const int MaxDiscordBytes = 8 * 1024 * 1024;
    private static readonly char[] InvalidFileChars = Path.GetInvalidFileNameChars();
    private static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".bmp"];
    private static readonly string[] TemplateTokens = ["{date}", "{system}", "{body}", "{lat}", "{lon}", "{cmdr}", "{ship}"];
    private static readonly int[] FileReadyDelaysMs = [120, 250, 400, 700, 1000, 1400, 1800];

    private readonly ConfigService _configService;

    private string SettingsLoc(string key)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;
        return SettingsTranslations.ForLanguage(lang)[key];
    }

    private string SettingsLocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, SettingsLoc(key), args);
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly IScreenshotImageConverter? _converter;
    private readonly IDiscoveryCardRenderer? _discoveryCardRenderer;
    private readonly DiscordIntegrationService? _discord;
    private readonly Lock _historyLock = new();
    private readonly List<ProcessedScreenshotItem> _recentItems = new();
    private long _historyVersion;
    private readonly List<Task> _pendingDiscordTasks = new();
    private readonly Channel<(JsonElement Data, DateTimeOffset Timestamp, ShipState StateSnapshot)> _queue;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Task _workerTask;
    private string _lastDiscoveryCardPath = "";
    private bool _lastDiscoveryCardHiddenLocation;
    private bool _lastDiscoveryCardHiddenCmdr;
    private bool _hasLatestDiscoveryCard;
    private int _disposed;

    public event Action<ProcessedScreenshotItem>? ScreenshotProcessed;

    public ScreenshotManagerService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents,
        IScreenshotImageConverter? converter = null,
        DiscordIntegrationService? discord = null,
        IDiscoveryCardRenderer? discoveryCardRenderer = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _converter = converter;
        _discord = discord;
        _discoveryCardRenderer = discoveryCardRenderer;

        _queue = Channel.CreateBounded<(JsonElement Data, DateTimeOffset Timestamp, ShipState StateSnapshot)>(new BoundedChannelOptions(16)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

        _workerTask = Task.Run(() => RunWorkerAsync(_disposeCts.Token));
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    public void ResetForCommanderSwitch()
    {
        lock (_historyLock)
        {
            _recentItems.Clear();
            Interlocked.Increment(ref _historyVersion);
            _lastDiscoveryCardPath = "";
            _lastDiscoveryCardHiddenLocation = false;
            _lastDiscoveryCardHiddenCmdr = false;
            _hasLatestDiscoveryCard = false;
        }
    }

    public long HistoryVersion => Volatile.Read(ref _historyVersion);

    public IReadOnlyList<ProcessedScreenshotItem> GetRecentScreenshots()
    {
        lock (_historyLock)
            return _recentItems.ToList();
    }

    public string LastDiscoveryCardPath
    {
        get { lock (_historyLock) return _lastDiscoveryCardPath; }
    }

    public bool LastDiscoveryCardHiddenLocation
    {
        get { lock (_historyLock) return _lastDiscoveryCardHiddenLocation; }
    }

    public bool LastDiscoveryCardHiddenCmdr
    {
        get { lock (_historyLock) return _lastDiscoveryCardHiddenCmdr; }
    }

    public bool LastDiscoveryCardHiddenSensitive
    {
        get { lock (_historyLock) return _lastDiscoveryCardHiddenLocation || _lastDiscoveryCardHiddenCmdr; }
    }

    public bool HasLatestDiscoveryCard
    {
        get { lock (_historyLock) return _hasLatestDiscoveryCard; }
    }

    /// <summary>
    /// Generates a shareable Discovery Card PNG by overlaying live StarSystem, Body, Gravity,
    /// Distance-to-Sol, Commander, and Ship metadata onto the latest Elite Dangerous screenshot.
    /// </summary>
    public async Task<DiscoveryCardResult> GenerateDiscoveryCardAsync(
        string? sourceImagePath = null,
        bool hideSensitiveInfo = false,
        string accentHex = "#FF7100",
        bool shareToDiscord = false,
        CancellationToken ct = default)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        if (Volatile.Read(ref _disposed) != 0)
            return new DiscoveryCardResult(false, "", "", "Screenshot manager disposed.", now);
        if (_discoveryCardRenderer is null)
            return new DiscoveryCardResult(false, "", "", SettingsLoc("screenCardRendererUnavailableMsg"), now);

        string srcFolder;
        string outFolder;
        bool cfgEnableDiscord;
        bool hideLoc;
        bool hideCmdr;
        lock (ConfigService.StateSyncRoot)
        {
            srcFolder = _configService.Current.ScreenshotSourceFolder;
            outFolder = _configService.Current.ScreenshotOutputFolder;
            cfgEnableDiscord = _configService.Current.EnableDiscord;
            var privacy = StreamerPrivacyService.CaptureSettings(_configService.Current);
            bool privacyDesktop = StreamerPrivacyService.ShouldRedact(privacy, "desktop");
            hideLoc = hideSensitiveInfo || (privacyDesktop && privacy.HideLocation);
            hideCmdr = hideSensitiveInfo || (privacyDesktop && privacy.HideTargetsAndCmdr);
        }

        CancellationTokenSource linkedCts;
        try
        {
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        }
        catch (ObjectDisposedException)
        {
            return new DiscoveryCardResult(false, "", "", "Screenshot manager disposed.", now);
        }
        using var linkedCtsGuard = linkedCts;
        var cardCt = linkedCts.Token;

        string source = await Task.Run(() => ResolveSourceImageForDiscoveryCard(sourceImagePath, outFolder, srcFolder), cardCt).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(source) || JournalEventHelpers.HasReparsePointInPath(source))
            return new DiscoveryCardResult(false, "", "", SettingsLoc("screenNoSourceFoundMsg"), now);

        ShipState state = _fileWatcher.State;
        string sys = hideLoc ? StreamerPrivacyService.RedactedTag : (string.IsNullOrWhiteSpace(state.CurrentSystem) ? "---" : state.CurrentSystem.Trim());
        string body = hideLoc ? StreamerPrivacyService.RedactedTag : (string.IsNullOrWhiteSpace(state.BodyName) ? "" : state.BodyName.Trim());
        string cmdr = hideCmdr ? StreamerPrivacyService.RedactedTag : (string.IsNullOrWhiteSpace(state.CommanderName) ? "CMDR" : state.CommanderName.Trim());
        string shipTypeTrim = (state.ShipType ?? "").Trim();
        string ship = hideCmdr
            ? StreamerPrivacyService.RedactedTag
            : (!string.IsNullOrWhiteSpace(state.ShipName) && !string.IsNullOrWhiteSpace(shipTypeTrim)
                ? $"{state.ShipName.Trim()} ({shipTypeTrim})"
                : (!string.IsNullOrWhiteSpace(state.ShipName) ? state.ShipName.Trim() : shipTypeTrim));
        double? rawGrav = state.ApproachBodyGravityG ?? state.Gravity;
        double? gravityG = rawGrav is double rg && double.IsFinite(rg) && rg > 0 ? rg : null;
        double? distSol = null;
        if (!hideLoc &&
            state.StarPos is { Length: >= 3 } &&
            double.IsFinite(state.StarPos[0]) &&
            double.IsFinite(state.StarPos[1]) &&
            double.IsFinite(state.StarPos[2]))
        {
            double rawDist = Math.Sqrt(
                (state.StarPos[0] * state.StarPos[0]) +
                (state.StarPos[1] * state.StarPos[1]) +
                (state.StarPos[2] * state.StarPos[2]));
            if (double.IsFinite(rawDist))
                distSol = Math.Round(rawDist, 1);
        }
        var matchedBody = !hideLoc && !string.IsNullOrWhiteSpace(body)
            ? state.ExplorationBodies.FirstOrDefault(b => string.Equals(b.BodyName, body, StringComparison.OrdinalIgnoreCase))
            : null;
        string? bodyClass = matchedBody is null
            ? null
            : (!string.IsNullOrWhiteSpace(matchedBody.PlanetClass) ? matchedBody.PlanetClass : matchedBody.StarType);
        string? species = state.ExobiologyTracker?.Species;

        string targetDirRoot = !string.IsNullOrWhiteSpace(outFolder)
            ? outFolder
            : (Path.GetDirectoryName(source) ?? Path.GetDirectoryName(HttpClientHeaderDefaults.GetRoamingDataPath("DiscoveryCards")) ?? Path.GetTempPath());
        string cardsDir = Path.Combine(targetDirRoot, "DiscoveryCards");
        if (JournalEventHelpers.HasReparsePointInPath(targetDirRoot) || JournalEventHelpers.HasReparsePointInPath(cardsDir))
            return new DiscoveryCardResult(false, "", "", SettingsLoc("screenCardDirReparseMsg"), now);
        try
        {
            Directory.CreateDirectory(cardsDir);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("ScreenshotManager", $"Failed creating DiscoveryCards folder '{cardsDir}': {ex.Message}");
            return new DiscoveryCardResult(false, "", "", SettingsLocFmt("screenCreateOutDirFailedFmt", AppDiagnosticsLogger.SanitizeText(ex.Message)), now);
        }

        string safeSys = SanitizePathSegment(hideLoc ? "REDACTED" : sys, 32);
        string cardPath = ResolveUniqueTargetPath(cardsDir, $"HUDnopy_Discovery_{now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}_{safeSys}", ".png");
        if (JournalEventHelpers.HasReparsePointInPath(cardPath))
            return new DiscoveryCardResult(false, "", "", SettingsLoc("screenCardOverwriteReparseMsg"), now);

        var overlay = new DiscoveryCardOverlayData(sys, body, bodyClass, gravityG, distSol, species, cmdr, ship, accentHex, now);
        (bool Ok, string ErrMsg) renderOutcome;
        try
        {
            renderOutcome = await Task.Run(() =>
            {
                bool rOk = _discoveryCardRenderer.RenderDiscoveryCard(source, cardPath, overlay, out string rErr);
                return (rOk, rErr);
            }, cardCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryDeleteSilently(cardPath);
            throw;
        }
        catch (Exception ex)
        {
            TryDeleteSilently(cardPath);
            AppDiagnosticsLogger.Warn("ScreenshotManager", $"Discovery card rendering failed: {ex.Message}");
            return new DiscoveryCardResult(false, "", "", ex.Message, now);
        }

        long cardLen = 0;
        if (renderOutcome.Ok && !JournalEventHelpers.HasReparsePointInPath(cardPath) && File.Exists(cardPath))
        {
            try { cardLen = new FileInfo(cardPath).Length; } catch { cardLen = 0; }
        }
        if (!renderOutcome.Ok || cardLen <= 0)
        {
            TryDeleteSilently(cardPath);
            return new DiscoveryCardResult(false, "", "", string.IsNullOrWhiteSpace(renderOutcome.ErrMsg) ? SettingsLoc("screenCardRenderFailedMsg") : renderOutcome.ErrMsg, now);
        }

        lock (_historyLock)
        {
            _lastDiscoveryCardPath = cardPath;
            _lastDiscoveryCardHiddenLocation = hideLoc;
            _lastDiscoveryCardHiddenCmdr = hideCmdr;
            _hasLatestDiscoveryCard = true;
        }

        var result = new DiscoveryCardResult(true, cardPath, Path.GetFileName(cardPath), $"Saved {Path.GetFileName(cardPath)}", now);

        if (shareToDiscord && cfgEnableDiscord && _discord is not null && cardLen <= MaxDiscordBytes)
        {
            try
            {
                var cardInfo = new FileInfo(cardPath);
                if (cardInfo.Exists && !JournalEventHelpers.HasReparsePointInPath(cardPath) && cardInfo.Length > 0 && cardInfo.Length <= MaxDiscordBytes)
                {
                    byte[] pngBytes = await File.ReadAllBytesAsync(cardPath, cardCt).ConfigureAwait(false);
                    if (pngBytes.Length > 0 && pngBytes.Length <= MaxDiscordBytes)
                    {
                        string title = string.IsNullOrWhiteSpace(body) ? $"📸 {sys}" : $"📸 {sys} · {body}";
                        await _discord.SendWebhookWithImageAsync(title, $"Discovery Card · CMDR {cmdr} · {ship}", pngBytes, result.FileName, 0xFF7100, cardCt).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppDiagnosticsLogger.Warn("ScreenshotManager", $"Discord upload failed for discovery card '{result.FileName}': {ex.Message}");
            }
        }

        return result;
    }

    private string ResolveSourceImageForDiscoveryCard(string? explicitPath, string outFolder, string srcFolder)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) &&
            IsSupportedImagePath(explicitPath) &&
            File.Exists(explicitPath) &&
            !JournalEventHelpers.HasReparsePointInPath(explicitPath))
        {
            return explicitPath;
        }

        string? recentOutputPath = null;
        lock (_historyLock)
        {
            if (_recentItems.Count > 0)
                recentOutputPath = _recentItems[0].OutputPath;
        }
        if (!string.IsNullOrWhiteSpace(recentOutputPath) &&
            IsSupportedImagePath(recentOutputPath) &&
            File.Exists(recentOutputPath) &&
            !JournalEventHelpers.HasReparsePointInPath(recentOutputPath))
        {
            return recentOutputPath;
        }

        string effectiveSrcFolder = string.IsNullOrWhiteSpace(srcFolder)
            ? AppConfig.GetDefaultScreenshotsPath()
            : srcFolder.Trim();

        string bestPath = "";
        DateTime bestUtc = DateTime.MinValue;

        void ScanDirectoryTopLevel(DirectoryInfo dirInfo)
        {
            foreach (var fi in dirInfo.EnumerateFiles("*.*", SearchOption.TopDirectoryOnly))
            {
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0 || !IsSupportedImagePath(fi.Name))
                    continue;
                DateTime mtime = fi.LastWriteTimeUtc;
                if (mtime > bestUtc)
                {
                    bestUtc = mtime;
                    bestPath = fi.FullName;
                }
            }
        }

        void ConsiderFolder(string dir, bool includeSubfolders)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir) || JournalEventHelpers.HasReparsePointInPath(dir))
                return;
            try
            {
                var rootInfo = new DirectoryInfo(dir);
                ScanDirectoryTopLevel(rootInfo);

                if (includeSubfolders)
                {
                    foreach (var subInfo in rootInfo.EnumerateDirectories("*", SearchOption.TopDirectoryOnly))
                    {
                        if ((subInfo.Attributes & FileAttributes.ReparsePoint) != 0)
                            continue;
                        if (string.Equals(subInfo.Name, "DiscoveryCards", StringComparison.OrdinalIgnoreCase))
                            continue;
                        ScanDirectoryTopLevel(subInfo);
                    }
                }
            }
            catch
            {
                // Ignore inaccessible directory
            }
        }

        ConsiderFolder(outFolder, includeSubfolders: true);
        ConsiderFolder(effectiveSrcFolder, includeSubfolders: false);
        return bestPath;
    }

    private static bool IsSupportedImagePath(string path)
    {
        string ext = Path.GetExtension(path);
        for (int i = 0; i < ImageExtensions.Length; i++)
        {
            if (string.Equals(ext, ImageExtensions[i], StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 ||
            gameEvent.IsHistorical ||
            gameEvent.IsReplay ||
            _fileWatcher.IsReplayMode)
        {
            return;
        }

        if (!string.Equals(gameEvent.EventType, "Screenshot", StringComparison.Ordinal))
            return;

        bool enabled;
        lock (ConfigService.StateSyncRoot)
            enabled = _configService.Current.EnableScreenshotManager;
        if (!enabled || _converter is null)
            return;

        // Clone the JsonElement and snapshot ShipState so both remain valid after WaitForFileReadyAsync / jump / CMDR switch
        JsonElement cloned = gameEvent.Data.Clone();
        ShipState stateSnapshot = _fileWatcher.State;
        _queue.Writer.TryWrite((cloned, gameEvent.Timestamp, stateSnapshot));
    }

    private async Task RunWorkerAsync(CancellationToken ct)
    {
        try
        {
            while (await _queue.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_queue.Reader.TryRead(out var job))
                {
                    ct.ThrowIfCancellationRequested();
                    try
                    {
                        await ProcessScreenshotEventAsync(job.Data, job.Timestamp, ct, job.StateSnapshot).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        AppDiagnosticsLogger.Warn("ScreenshotManager", $"Screenshot processing failed: {ex.Message}");
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown
        }
    }

    /// <summary>
    /// Processes a single Journal <c>Screenshot</c> event payload and returns the result for diagnostics or tests.
    /// </summary>
    public async Task<(bool Processed, ProcessedScreenshotItem? Item, string Message)> ProcessScreenshotEventAsync(
        JsonElement data,
        DateTimeOffset timestampUtc,
        CancellationToken ct = default,
        ShipState? stateSnapshot = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, null, "Screenshot manager disposed.");

        bool enabled;
        string cfgSourceFolder;
        string cfgOutputFolder;
        string cfgFormat;
        bool cfgSubfolderBySystem;
        string cfgTemplate;
        int cfgJpegQuality;
        bool cfgDeleteOriginalBmp;
        bool cfgSendToDiscord;
        bool cfgEnableDiscord;
        bool privacyHideLocation;
        bool privacyHideCmdr;

        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            enabled = cfg.EnableScreenshotManager;
            cfgSourceFolder = cfg.ScreenshotSourceFolder;
            cfgOutputFolder = cfg.ScreenshotOutputFolder;
            cfgFormat = cfg.ScreenshotFormat;
            cfgSubfolderBySystem = cfg.ScreenshotSubfolderBySystem;
            cfgTemplate = cfg.ScreenshotFilenameTemplate;
            cfgJpegQuality = cfg.ScreenshotJpegQuality;
            cfgDeleteOriginalBmp = cfg.ScreenshotDeleteOriginalBmp;
            cfgSendToDiscord = cfg.ScreenshotSendToDiscord;
            cfgEnableDiscord = cfg.EnableDiscord;
            bool privacyGlobal = cfg.StreamerPrivacyEnabled &&
                                 !string.Equals(StreamerPrivacyService.NormalizeScope(cfg.StreamerPrivacyScope), "obs-only", StringComparison.Ordinal);
            privacyHideLocation = privacyGlobal && cfg.StreamerPrivacyHideLocation;
            privacyHideCmdr = privacyGlobal && cfg.StreamerPrivacyHideTargetsAndCmdr;
        }

        if (!enabled)
            return (false, null, SettingsLoc("screenManagerDisabledMsg"));
        if (_converter is null)
            return (false, null, SettingsLoc("screenNoConverterMsg"));

        string rawFilename = JsonElementExtensions.GetStr(data, "Filename") ?? "";
        string safeSourceName = ExtractSafeFileName(rawFilename);
        if (string.IsNullOrWhiteSpace(safeSourceName))
            return (false, null, SettingsLoc("screenInvalidFilenameMsg"));

        if (!safeSourceName.EndsWith(".bmp", StringComparison.OrdinalIgnoreCase))
            return (false, null, SettingsLocFmt("screenSkippedNonBmpFmt", safeSourceName));

        string sourceFolder = string.IsNullOrWhiteSpace(cfgSourceFolder)
            ? AppConfig.GetDefaultScreenshotsPath()
            : cfgSourceFolder.Trim();

        if (!Directory.Exists(sourceFolder) || JournalEventHelpers.HasReparsePointInPath(sourceFolder))
            return (false, null, SettingsLocFmt("screenSourceFolderInvalidFmt", sourceFolder));

        StringComparison pathCmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string sourceRootFull = EnsureTrailingSlash(Path.GetFullPath(sourceFolder));
        string sourcePath = Path.GetFullPath(Path.Combine(sourceRootFull, safeSourceName));
        if (!sourcePath.StartsWith(sourceRootFull, pathCmp))
            return (false, null, SettingsLoc("screenPathOutsideSourceMsg"));
        if (JournalEventHelpers.HasReparsePointInPath(sourcePath))
            return (false, null, SettingsLoc("screenFileReparseMsg"));

        if (!await WaitForFileReadyAsync(sourcePath, ct).ConfigureAwait(false))
            return (false, null, SettingsLocFmt("screenSourceMissingFmt", safeSourceName));
        if (JournalEventHelpers.HasReparsePointInPath(sourcePath))
            return (false, null, SettingsLoc("screenFileReparseMsg"));

        var state = stateSnapshot ?? _fileWatcher.State;
        string? evSystem = JsonElementExtensions.GetStr(data, "System");
        string systemName = (!string.IsNullOrWhiteSpace(evSystem) ? evSystem : (state.CurrentSystem ?? "")).Trim();
        if (string.IsNullOrWhiteSpace(systemName) ||
            systemName == "---" ||
            systemName.Equals("Unknown", StringComparison.OrdinalIgnoreCase) ||
            systemName.Equals("Desconocido", StringComparison.OrdinalIgnoreCase))
        {
            systemName = "Unknown_System";
        }

        string? evBody = JsonElementExtensions.GetStr(data, "Body");
        string bodyName = (!string.IsNullOrWhiteSpace(evBody) ? evBody : (state.BodyName ?? "")).Trim();
        double? lat = TryGetDouble(data, "Latitude")
            ?? (state.HasLatLong && double.IsFinite(state.Latitude) ? state.Latitude : null);
        double? lon = TryGetDouble(data, "Longitude")
            ?? (state.HasLatLong && double.IsFinite(state.Longitude) ? state.Longitude : null);
        string cmdr = string.IsNullOrWhiteSpace(state.CommanderName) ? "CMDR" : state.CommanderName.Trim();
        string ship = string.IsNullOrWhiteSpace(state.ShipName) ? (state.ShipType ?? "Ship") : state.ShipName.Trim();

        string format = string.Equals(cfgFormat, "jpg", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(cfgFormat, "jpeg", StringComparison.OrdinalIgnoreCase)
            ? "jpg"
            : "png";
        string ext = format == "jpg" ? ".jpg" : ".png";

        string fileSystemName = privacyHideLocation ? "REDACTED" : systemName;
        string fileBodyName = privacyHideLocation ? (string.IsNullOrWhiteSpace(bodyName) ? "" : "REDACTED") : bodyName;
        double? fileLat = privacyHideLocation ? null : lat;
        double? fileLon = privacyHideLocation ? null : lon;
        string fileCmdr = privacyHideCmdr ? "REDACTED" : cmdr;
        string fileShip = privacyHideCmdr ? "REDACTED" : ship;

        string baseOutputDir = string.IsNullOrWhiteSpace(cfgOutputFolder)
            ? sourceFolder
            : cfgOutputFolder.Trim();
        if (JournalEventHelpers.HasReparsePointInPath(baseOutputDir))
            return (false, null, SettingsLoc("screenOutDirReparseMsg"));
        string targetDir = cfgSubfolderBySystem
            ? Path.Combine(baseOutputDir, SanitizePathSegment(fileSystemName, 48))
            : baseOutputDir;
        if (JournalEventHelpers.HasReparsePointInPath(targetDir))
            return (false, null, SettingsLoc("screenTargetDirReparseMsg"));
        try
        {
            Directory.CreateDirectory(targetDir);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("ScreenshotManager", $"Failed creating output directory '{targetDir}': {ex.Message}");
            return (false, null, SettingsLocFmt("screenCreateOutDirFailedFmt", AppDiagnosticsLogger.SanitizeText(ex.Message)));
        }

        string baseName = FormatTemplateFilename(
            cfgTemplate,
            timestampUtc,
            fileSystemName,
            fileBodyName,
            fileLat,
            fileLon,
            fileCmdr,
            fileShip);
        string targetPath = ResolveUniqueTargetPath(targetDir, baseName, ext);
        if (JournalEventHelpers.HasReparsePointInPath(targetPath))
            return (false, null, SettingsLoc("screenTargetFileReparseMsg"));

        long originalBytes;
        try
        {
            originalBytes = new FileInfo(sourcePath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (false, null, SettingsLocFmt("screenSourceUnavailableFmt", AppDiagnosticsLogger.SanitizeText(ex.Message)));
        }
        var metadata = new ScreenshotMetadata(
            privacyHideLocation ? StreamerPrivacyService.RedactedTag : systemName,
            privacyHideLocation && !string.IsNullOrWhiteSpace(bodyName) ? StreamerPrivacyService.RedactedTag : bodyName,
            privacyHideCmdr ? StreamerPrivacyService.RedactedTag : cmdr,
            privacyHideCmdr ? StreamerPrivacyService.RedactedTag : ship,
            fileLat,
            fileLon,
            timestampUtc);
        int quality = Math.Clamp(cfgJpegQuality, 50, 100);

        bool converted;
        string convertErr;
        try
        {
            converted = _converter.ConvertBmp(sourcePath, targetPath, format, quality, metadata, out convertErr);
        }
        catch (Exception ex)
        {
            TryDeleteSilently(targetPath);
            AppDiagnosticsLogger.Warn("ScreenshotManager", $"Failed to convert '{safeSourceName}': {ex.Message}");
            return (false, null, ex.Message);
        }

        if (!converted)
        {
            TryDeleteSilently(targetPath);
            string err = string.IsNullOrWhiteSpace(convertErr) ? SettingsLoc("screenConvertFailedMsg") : convertErr;
            AppDiagnosticsLogger.Warn("ScreenshotManager", $"Failed to convert '{safeSourceName}': {err}");
            return (false, null, err);
        }

        if (!File.Exists(targetPath))
            return (false, null, SettingsLoc("screenConvertedNotCreatedMsg"));

        long convertedBytes;
        try
        {
            convertedBytes = new FileInfo(targetPath).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            TryDeleteSilently(targetPath);
            return (false, null, SettingsLocFmt("screenConvertedUnavailableFmt", AppDiagnosticsLogger.SanitizeText(ex.Message)));
        }
        if (convertedBytes <= 0)
        {
            TryDeleteSilently(targetPath);
            return (false, null, SettingsLoc("screenConvertedEmptyMsg"));
        }

        bool deletedOriginal = false;
        if (cfgDeleteOriginalBmp &&
            !string.Equals(Path.GetFullPath(sourcePath), Path.GetFullPath(targetPath), pathCmp) &&
            !JournalEventHelpers.HasReparsePointInPath(sourcePath))
        {
            try
            {
                File.Delete(sourcePath);
                deletedOriginal = !File.Exists(sourcePath);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("ScreenshotManager", $"Could not delete original BMP '{safeSourceName}': {ex.Message}");
            }
        }

        int savedPct = originalBytes > 0
            ? Math.Clamp((int)Math.Round((1.0 - (double)convertedBytes / originalBytes) * 100.0), -100, 99)
            : 0;

        var item = new ProcessedScreenshotItem(
            TimestampUtc: timestampUtc,
            SourceFileName: safeSourceName,
            OutputPath: targetPath,
            OutputFileName: Path.GetFileName(targetPath),
            Format: format.ToUpperInvariant(),
            SystemName: systemName,
            BodyName: bodyName,
            Latitude: lat,
            Longitude: lon,
            OriginalBytes: originalBytes,
            ConvertedBytes: convertedBytes,
            SavedPercent: savedPct,
            DeletedOriginal: deletedOriginal);

        lock (_historyLock)
        {
            _recentItems.Insert(0, item);
            if (_recentItems.Count > MaxRecentItems)
                _recentItems.RemoveRange(MaxRecentItems, _recentItems.Count - MaxRecentItems);
            Interlocked.Increment(ref _historyVersion);
        }

        PublishScreenshotProcessed(item);
        AppDiagnosticsLogger.Info("ScreenshotManager",
            $"Converted '{safeSourceName}' ({originalBytes / 1024} KB) -> '{item.OutputFileName}' ({convertedBytes / 1024} KB, -{savedPct}%).");

        if (cfgSendToDiscord && cfgEnableDiscord && _discord is not null && Volatile.Read(ref _disposed) == 0)
            StartTrackedDiscordUpload(item, cmdr, privacyHideLocation, privacyHideCmdr, ct);

        return (true, item, SettingsLocFmt("screenConvertedOkFmt", item.OutputFileName));
    }

    private void StartTrackedDiscordUpload(
        ProcessedScreenshotItem item,
        string commanderName,
        bool hideLocation,
        bool hideCmdr,
        CancellationToken callerCt)
    {
        Task? uploadTask = null;
        lock (_historyLock)
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;

            uploadTask = Task.Run(async () =>
            {
                try
                {
                    using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(callerCt, _disposeCts.Token);
                    await TrySendConvertedToDiscordAsync(item, commanderName, hideLocation, hideCmdr, linkedCts.Token).ConfigureAwait(false);
                }
                catch (ObjectDisposedException)
                {
                    // Disposed concurrently before starting upload
                }
                finally
                {
                    lock (_historyLock)
                    {
                        if (uploadTask is not null)
                            _pendingDiscordTasks.Remove(uploadTask);
                    }
                }
            });
            _pendingDiscordTasks.Add(uploadTask);
        }
    }

    private async Task TrySendConvertedToDiscordAsync(
        ProcessedScreenshotItem item,
        string commanderName,
        bool hideLocation,
        bool hideCmdr,
        CancellationToken ct)
    {
        try
        {
            if (_discord is null || item.ConvertedBytes <= 0 || item.ConvertedBytes > MaxDiscordBytes)
            {
                if (item.ConvertedBytes > MaxDiscordBytes)
                    AppDiagnosticsLogger.Warn("ScreenshotManager", $"Skipped Discord upload for '{item.OutputFileName}': file exceeds 8 MB webhook limit.");
                return;
            }

            var fi = new FileInfo(item.OutputPath);
            if (!fi.Exists || JournalEventHelpers.HasReparsePointInPath(item.OutputPath) || fi.Length <= 0 || fi.Length > MaxDiscordBytes)
                return;

            byte[] bytes = await File.ReadAllBytesAsync(item.OutputPath, ct).ConfigureAwait(false);
            if (bytes.Length <= 0 || bytes.Length > MaxDiscordBytes)
                return;

            string displaySystem = hideLocation ? StreamerPrivacyService.RedactedTag : item.SystemName;
            string displayBody = hideLocation
                ? (string.IsNullOrWhiteSpace(item.BodyName) ? "" : StreamerPrivacyService.RedactedTag)
                : item.BodyName;
            string displayCmdr = hideCmdr ? StreamerPrivacyService.RedactedTag : commanderName;
            string bodyPart = string.IsNullOrWhiteSpace(displayBody) ? "" : $" · {displayBody}";
            string coordsPart = !hideLocation && item.Latitude.HasValue && item.Longitude.HasValue
                ? $" ({item.Latitude.Value.ToString("0.00", CultureInfo.InvariantCulture)}, {item.Longitude.Value.ToString("0.00", CultureInfo.InvariantCulture)})"
                : "";
            string title = $"📸 {displaySystem}{bodyPart}";
            string desc = $"CMDR {displayCmdr} · {displaySystem}{bodyPart}{coordsPart}";
            string uploadFileName = (hideLocation || hideCmdr)
                ? $"screenshot.{(string.Equals(item.Format, "JPG", StringComparison.OrdinalIgnoreCase) ? "jpg" : "png")}"
                : item.OutputFileName;
            await _discord.SendWebhookWithImageAsync(title, desc, bytes, uploadFileName, 0xFF7100, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            AppDiagnosticsLogger.Warn("ScreenshotManager", $"Discord upload failed for '{item.OutputFileName}': {ex.Message}");
        }
    }

    private static string ExtractSafeFileName(string rawFilename)
    {
        if (string.IsNullOrWhiteSpace(rawFilename))
            return "";
        string normalized = rawFilename.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        foreach (string segment in normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            string trimmed = segment.Trim();
            if (trimmed is "." or ".." || trimmed.Contains("..", StringComparison.Ordinal))
                return "";
        }
        string name = Path.GetFileName(normalized).Trim();
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.Contains("..", StringComparison.Ordinal))
            return "";
        if (name.IndexOf(':') >= 0 || name.IndexOfAny(InvalidFileChars) >= 0)
            return "";
        int dotIdx = name.IndexOf('.');
        string stem = (dotIdx >= 0 ? name[..dotIdx] : name).TrimEnd('.', ' ');
        if (IsReservedWindowsDeviceName(stem))
            return "";
        return name;
    }

    private static string EnsureTrailingSlash(string path) =>
        path.EndsWith(Path.DirectorySeparatorChar) ? path : path + Path.DirectorySeparatorChar;

    private static async Task<bool> WaitForFileReadyAsync(string path, CancellationToken ct)
    {
        for (int attempt = 0; attempt <= FileReadyDelaysMs.Length; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(path);
                if (info.Exists && info.Length > 0)
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                    if (stream.Length > 0)
                        return true;
                }
            }
            catch (IOException)
            {
                // Still being written by Elite Dangerous
            }
            catch (UnauthorizedAccessException)
            {
                // Still locked
            }

            if (attempt < FileReadyDelaysMs.Length)
                await Task.Delay(FileReadyDelaysMs[attempt], ct).ConfigureAwait(false);
        }
        return false;
    }

    internal static string FormatTemplateFilename(
        string? template,
        DateTimeOffset timestampUtc,
        string systemName,
        string bodyName,
        double? lat,
        double? lon,
        string cmdr,
        string ship)
    {
        string pattern = string.IsNullOrWhiteSpace(template) ? "{date}_{system}_{body}" : template.Trim();
        string dateStr = timestampUtc.ToLocalTime().ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture);
        string sysSafe = SanitizePathSegment(systemName, 40);
        string bodySafe = string.IsNullOrWhiteSpace(bodyName) ? "" : SanitizePathSegment(bodyName, 36);
        string latStr = lat.HasValue ? lat.Value.ToString("0.00", CultureInfo.InvariantCulture) : "";
        string lonStr = lon.HasValue ? lon.Value.ToString("0.00", CultureInfo.InvariantCulture) : "";
        string cmdrSafe = SanitizePathSegment(cmdr, 24);
        string shipSafe = SanitizePathSegment(ship, 24);

        string rendered = RenderTemplateSinglePass(pattern, dateStr, sysSafe, bodySafe, latStr, lonStr, cmdrSafe, shipSafe);
        if (string.IsNullOrWhiteSpace(rendered))
            return $"ED_{dateStr}";

        // SanitizePathSegment trims '-', '_', '.', ' ' before checking reserved Windows device names
        // and preserves any leading '_' it adds to neutralize CON/PRN/AUX/NUL/COM1-9/LPT1-9.
        string cleaned = SanitizePathSegment(rendered, 110);
        return string.IsNullOrWhiteSpace(cleaned) ? $"ED_{dateStr}" : cleaned;
    }

    private static string RenderTemplateSinglePass(
        string pattern,
        string dateStr,
        string sysSafe,
        string bodySafe,
        string latStr,
        string lonStr,
        string cmdrSafe,
        string shipSafe)
    {
        var sb = new StringBuilder(pattern.Length + 64);
        int i = 0;
        while (i < pattern.Length)
        {
            if (pattern[i] == '{')
            {
                bool matched = false;
                for (int t = 0; t < TemplateTokens.Length; t++)
                {
                    string token = TemplateTokens[t];
                    if (string.Compare(pattern, i, token, 0, token.Length, StringComparison.OrdinalIgnoreCase) == 0)
                    {
                        sb.Append(t switch
                        {
                            0 => dateStr,
                            1 => sysSafe,
                            2 => bodySafe,
                            3 => latStr,
                            4 => lonStr,
                            5 => cmdrSafe,
                            _ => shipSafe
                        });
                        i += token.Length;
                        matched = true;
                        break;
                    }
                }
                if (matched)
                    continue;
            }
            sb.Append(pattern[i]);
            i++;
        }
        return sb.ToString();
    }

    internal static string SanitizePathSegment(string? raw, int maxLen)
    {
        if (string.IsNullOrWhiteSpace(raw) || maxLen <= 0)
            return "Unknown";
        var sb = new StringBuilder(Math.Min(raw.Length, maxLen));
        bool prevUnderscore = false;
        string trimmedInput = raw.Trim();
        for (int i = 0; i < trimmedInput.Length; i++)
        {
            char ch = trimmedInput[i];
            if (char.IsLowSurrogate(ch))
                continue;
            if (char.IsHighSurrogate(ch))
            {
                if (i + 1 < trimmedInput.Length && char.IsLowSurrogate(trimmedInput[i + 1]) && sb.Length + 2 <= maxLen)
                {
                    sb.Append(ch);
                    sb.Append(trimmedInput[i + 1]);
                    prevUnderscore = false;
                }
                i++;
                continue;
            }

            char mapped = (Array.IndexOf(InvalidFileChars, ch) >= 0 || ch is '/' or '\\' or ':' or ' ') ? '_' : ch;
            if (mapped == '_' && prevUnderscore)
                continue;
            if (sb.Length >= maxLen)
                break;
            sb.Append(mapped);
            prevUnderscore = mapped == '_';
        }
        string result = sb.ToString().Trim('_', '-', '.', ' ');
        if (string.IsNullOrWhiteSpace(result))
            return "Unknown";

        int dotIdx = result.IndexOf('.');
        string stem = dotIdx >= 0 ? result[..dotIdx] : result;
        if (IsReservedWindowsDeviceName(stem))
        {
            string prefixed = "_" + result;
            result = TruncateSurrogateSafe(prefixed, maxLen);
        }
        return result;
    }

    private static string TruncateSurrogateSafe(string text, int maxLen)
    {
        if (text.Length <= maxLen)
            return text;
        int len = Math.Max(0, maxLen);
        if (len > 0 && char.IsHighSurrogate(text[len - 1]))
            len--;
        return text[..len];
    }

    private static bool IsReservedWindowsDeviceName(string stem)
    {
        if (stem.Length is < 3 or > 4)
            return false;
        string upper = stem.ToUpperInvariant();
        if (upper is "CON" or "PRN" or "AUX" or "NUL")
            return true;
        return upper.Length == 4 &&
               (upper.StartsWith("COM", StringComparison.Ordinal) || upper.StartsWith("LPT", StringComparison.Ordinal)) &&
               upper[3] is >= '1' and <= '9';
    }

    private void PublishScreenshotProcessed(ProcessedScreenshotItem item)
    {
        foreach (var handler in Delegate.EnumerateInvocationList(ScreenshotProcessed))
        {
            try { handler(item); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("ScreenshotManager", $"ScreenshotProcessed subscriber failed: {ex.Message}"); }
        }
    }

    private static string ResolveUniqueTargetPath(string dir, string baseName, string ext)
    {
        string candidate = Path.Combine(dir, baseName + ext);
        if (!File.Exists(candidate))
            return candidate;

        for (int i = 2; i <= 999; i++)
        {
            candidate = Path.Combine(dir, $"{baseName}_{i}{ext}");
            if (!File.Exists(candidate))
                return candidate;
        }
        int maxBase = Math.Max(1, 110 - 33);
        string truncatedBase = TruncateSurrogateSafe(baseName, maxBase);
        return Path.Combine(dir, $"{truncatedBase}_{Guid.NewGuid():N}{ext}");
    }

    private static double? TryGetDouble(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var val) &&
        val.ValueKind == JsonValueKind.Number &&
        val.TryGetDouble(out double d) &&
        double.IsFinite(d)
            ? d
            : null;

    private static void TryDeleteSilently(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        _queue.Writer.TryComplete();
        try { _disposeCts.Cancel(); } catch { }
        try { _workerTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
        Task[] pendingUploads;
        lock (_historyLock)
            pendingUploads = _pendingDiscordTasks.ToArray();
        if (pendingUploads.Length > 0)
        {
            try { Task.WaitAll(pendingUploads, TimeSpan.FromSeconds(2)); } catch { }
        }
        _disposeCts.Dispose();
    }
}
