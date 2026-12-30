// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Audio/PiperTtsService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Portable Piper neural TTS engine manager, voice downloader, and ONNX WAV synthesizer.
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Formats.Tar;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;

namespace HUDnopy.Services;

/// <summary>
/// Portable Piper neural TTS engine manager, voice downloader, and ONNX WAV synthesizer.
/// </summary>
public sealed record PiperVoiceInfo(
    string Id,
    string Language,
    string DisplayName,
    string HuggingFaceRelativePath,
    bool IsPrimaryForLanguage);

public sealed class PiperTtsService : IDisposable
{
    private const string PiperReleaseZipUrl =
        "https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_windows_amd64.zip";
    private const string PiperLinuxReleaseTarGzUrl =
        "https://github.com/rhasspy/piper/releases/download/2023.11.14-2/piper_linux_x86_64.tar.gz";
    private const string HuggingFaceVoicesBaseUrl =
        "https://huggingface.co/rhasspy/piper-voices/resolve/main/";

    public static readonly IReadOnlyList<PiperVoiceInfo> Catalog = new[]
    {
        new PiperVoiceInfo("es_ES-davefx-medium", "es-ES", "Español (España) — DaveFX (Natural)", "es/es_ES/davefx/medium/es_ES-davefx-medium.onnx", true),
        new PiperVoiceInfo("es_ES-sharvard-medium", "es-ES", "Español (España) — Sharvard", "es/es_ES/sharvard/medium/es_ES-sharvard-medium.onnx", false),
        new PiperVoiceInfo("es_MX-claude-high", "es-ES", "Español (México) — Claude (Alta calidad)", "es/es_MX/claude/high/es_MX-claude-high.onnx", false),
        new PiperVoiceInfo("en_GB-alba-medium", "en-GB", "English (UK) — Alba (COVAS style)", "en/en_GB/alba/medium/en_GB-alba-medium.onnx", true),
        new PiperVoiceInfo("en_GB-northern_english_male-medium", "en-GB", "English (UK) — Northern Male", "en/en_GB/northern_english_male/medium/en_GB-northern_english_male-medium.onnx", false),
        new PiperVoiceInfo("en_US-lessac-medium", "en-GB", "English (US) — Lessac", "en/en_US/lessac/medium/en_US-lessac-medium.onnx", false),
        new PiperVoiceInfo("fr_FR-siwis-medium", "fr-FR", "Français — Siwis", "fr/fr_FR/siwis/medium/fr_FR-siwis-medium.onnx", true),
        new PiperVoiceInfo("fr_FR-tom-medium", "fr-FR", "Français — Tom (Male)", "fr/fr_FR/tom/medium/fr_FR-tom-medium.onnx", false),
        new PiperVoiceInfo("de_DE-thorsten-medium", "de-DE", "Deutsch — Thorsten", "de/de_DE/thorsten/medium/de_DE-thorsten-medium.onnx", true),
        new PiperVoiceInfo("de_DE-kerstin-low", "de-DE", "Deutsch — Kerstin (Female)", "de/de_DE/kerstin/low/de_DE-kerstin-low.onnx", false),
        new PiperVoiceInfo("ru_RU-dmitri-medium", "ru-RU", "Русский — Dmitri", "ru/ru_RU/dmitri/medium/ru_RU-dmitri-medium.onnx", true),
        new PiperVoiceInfo("ru_RU-irina-medium", "ru-RU", "Русский — Irina", "ru/ru_RU/irina/medium/ru_RU-irina-medium.onnx", false),
        new PiperVoiceInfo("pt_BR-faber-medium", "pt-BR", "Português (BR) — Faber", "pt/pt_BR/faber/medium/pt_BR-faber-medium.onnx", true),
        new PiperVoiceInfo("pt_BR-edresson-low", "pt-BR", "Português (BR) — Edresson", "pt/pt_BR/edresson/low/pt_BR-edresson-low.onnx", false)
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions IndentedUnsafeJsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private const int MaxZipEntries = 512;
    private const long MaxZipUncompressedBytes = 250L * 1024 * 1024;
    private const long MaxZipDownloadBytes = 150L * 1024 * 1024;
    private const long MaxOnnxDownloadBytes = 250L * 1024 * 1024;
    private const long MaxJsonDownloadBytes = 5L * 1024 * 1024;

    private readonly HttpClient _httpClient;
    private readonly SemaphoreSlim _downloadLock = new(1, 1);
    private readonly SemaphoreSlim _synthLock = new(1, 1);
    private readonly Lock _daemonProcLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly ConcurrentDictionary<string, byte> _sanitizedConfigs = new(StringComparer.OrdinalIgnoreCase);
    private Process? _daemonProcess;
    private string _daemonKey = "";
    private volatile string? _cachedExePath;
    private volatile string _lastError = "";
    private long _lastMissingExeCheckTick;

    public string BaseDirectory { get; }
    public string VoicesDirectory { get; }
    private string _uiLanguage = "en-GB";

    public string UiLanguage
    {
        get => Volatile.Read(ref _uiLanguage);
        set => Volatile.Write(ref _uiLanguage, string.IsNullOrWhiteSpace(value) ? "en-GB" : value);
    }

    private string PiperLoc(string key) => SettingsTranslations.ForLanguage(UiLanguage)[key];

    private string PiperLocFmt(string key, params object[] args) =>
        string.Format(LanguageCatalog.GetCulture(UiLanguage), SettingsTranslations.ForLanguage(UiLanguage)[key], args);

    public string LastError { get => _lastError; private set => _lastError = value; }

    public PiperTtsService()
    {
        BaseDirectory = HttpClientHeaderDefaults.GetLocalDataPath("Piper");
        VoicesDirectory = Path.Combine(BaseDirectory, "voices");
        _httpClient = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromMinutes(5), allowAutoRedirect: false);
    }

    private static string PiperExecutableName => OperatingSystem.IsWindows() ? "piper.exe" : "piper";

    private static bool IsValidPiperBinary(string exePath)
    {
        if (!File.Exists(exePath) || JournalEventHelpers.HasReparsePointInPath(exePath))
            return false;
        string? dir = Path.GetDirectoryName(exePath);
        if (string.IsNullOrEmpty(dir))
            return false;
        if (!Directory.Exists(Path.Combine(dir, "espeak-ng-data")))
            return false;
        if (OperatingSystem.IsWindows())
            return File.Exists(Path.Combine(dir, "onnxruntime.dll"));

        try
        {
            return Directory.EnumerateFiles(dir, "libonnxruntime.so*").Any() ||
                   Directory.EnumerateFiles(dir, "libpiper_phonemize.so*").Any();
        }
        catch
        {
            return false;
        }
    }

    public string? FindPiperExecutable()
    {
        if (!string.IsNullOrEmpty(_cachedExePath) && IsValidPiperBinary(_cachedExePath))
            return _cachedExePath;

        long missingTick = Volatile.Read(ref _lastMissingExeCheckTick);
        if (missingTick != 0 && Environment.TickCount64 - missingTick < 5000)
            return null;

        string exeName = PiperExecutableName;
        string[] localCandidates =
        {
            Path.Combine(BaseDirectory, "piper", exeName),
            Path.Combine(BaseDirectory, exeName)
        };
        foreach (string candidate in localCandidates)
        {
            if (IsValidPiperBinary(candidate))
            {
                Volatile.Write(ref _lastMissingExeCheckTick, 0);
                return _cachedExePath = candidate;
            }
        }

        if (Directory.Exists(BaseDirectory))
        {
            try
            {
                string? found = Directory.EnumerateFiles(BaseDirectory, exeName, SearchOption.AllDirectories)
                    .FirstOrDefault(IsValidPiperBinary);
                if (found is not null)
                {
                    Volatile.Write(ref _lastMissingExeCheckTick, 0);
                    return _cachedExePath = found;
                }
            }
            catch
            {
            }
        }

        // Check whether a complete Piper installation already exists on PATH (skipping relative entries to prevent CWE-426)
        string? pathExe = FindExecutableInPathEnv(Environment.GetEnvironmentVariable("PATH"), exeName, IsValidPiperBinary);
        if (pathExe is not null)
        {
            Volatile.Write(ref _lastMissingExeCheckTick, 0);
            return _cachedExePath = pathExe;
        }

        Volatile.Write(ref _lastMissingExeCheckTick, Environment.TickCount64);
        return null;
    }

    internal static string? FindExecutableInPathEnv(string? pathEnv, string exeName, Func<string, bool> validator)
    {
        if (string.IsNullOrWhiteSpace(pathEnv) || string.IsNullOrWhiteSpace(exeName))
            return null;

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!Path.IsPathFullyQualified(dir))
                continue;
            try
            {
                string candidate = Path.Combine(dir, exeName);
                if (validator(candidate))
                    return candidate;
            }
            catch
            {
                // Ignore invalid paths in PATH
            }
        }
        return null;
    }

    public bool IsEngineInstalled() => FindPiperExecutable() is not null;

    public string GetVoiceModelPath(string voiceId)
    {
        if (string.IsNullOrWhiteSpace(voiceId) ||
            voiceId.Contains('/') ||
            voiceId.Contains('\\') ||
            voiceId.Contains("..", StringComparison.Ordinal))
        {
            throw new ArgumentException("Invalid Piper voice identifier.", nameof(voiceId));
        }

        string rootFull = Path.GetFullPath(VoicesDirectory);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
            rootFull += Path.DirectorySeparatorChar;
        string combined = Path.GetFullPath(Path.Combine(rootFull, $"{voiceId}.onnx"));
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!combined.StartsWith(rootFull, pathComparison))
            throw new ArgumentException("Piper voice path escapes voices directory.", nameof(voiceId));

        return combined;
    }

    public bool IsVoiceInstalled(string voiceId)
    {
        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(VoicesDirectory))
                return false;
            string onnx = GetVoiceModelPath(voiceId);
            string json = onnx + ".json";
            var onnxInfo = new FileInfo(onnx);
            var jsonInfo = new FileInfo(json);
            return onnxInfo.Exists && !JournalEventHelpers.IsFileInfoReparsePoint(onnxInfo) && onnxInfo.Length > 1_000_000 &&
                   jsonInfo.Exists && !JournalEventHelpers.IsFileInfoReparsePoint(jsonInfo) && jsonInfo.Length > 100;
        }
        catch
        {
            return false;
        }
    }

    public PiperVoiceInfo? ResolveVoice(string configuredVoiceId, string interfaceLanguage)
    {
        if (!string.IsNullOrWhiteSpace(configuredVoiceId) &&
            !configuredVoiceId.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return Catalog.FirstOrDefault(v => string.Equals(v.Id, configuredVoiceId, StringComparison.OrdinalIgnoreCase));
        }

        return Catalog.FirstOrDefault(v =>
                   v.IsPrimaryForLanguage &&
                   string.Equals(v.Language, interfaceLanguage, StringComparison.OrdinalIgnoreCase))
               ?? Catalog[0];
    }

    public async Task<(bool Success, string Message)> EnsureEngineInstalledAsync(
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (IsDisposed)
            return (false, "Piper TTS service is disposed.");

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        var opCt = linkedCts.Token;

        bool lockAcquired = false;
        try
        {
            await _downloadLock.WaitAsync(opCt).ConfigureAwait(false);
            lockAcquired = true;
            return await EnsureEngineInstalledLockedAsync(progress, opCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsDisposed && !ct.IsCancellationRequested)
        {
            return (false, "Piper TTS service is disposed.");
        }
        finally
        {
            if (lockAcquired)
                try { _downloadLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task<(bool Success, string Message)> EnsureEngineInstalledLockedAsync(
        IProgress<string>? progress,
        CancellationToken ct)
    {
        if (IsEngineInstalled())
            return (true, "Piper OK");
        if ((!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux()) ||
            System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64)
            return (false, PiperLoc("piperUnsupportedPlatformMsg"));

        bool isWindows = OperatingSystem.IsWindows();
        string archiveUrl = isWindows ? PiperReleaseZipUrl : PiperLinuxReleaseTarGzUrl;
        string archiveName = isWindows ? "piper_windows_amd64.zip" : "piper_linux_x86_64.tar.gz";

        if (JournalEventHelpers.HasReparsePointInPath(BaseDirectory))
            return (false, PiperLoc("piperSymlinkBlockedMsg"));
        Directory.CreateDirectory(BaseDirectory);
        string tempArchive = Path.Combine(BaseDirectory, $"{archiveName}.{Environment.ProcessId}.{Guid.NewGuid():N}.part");
        string finalArchive = Path.Combine(BaseDirectory, archiveName);
        string stagingDir = Path.Combine(BaseDirectory, $".staging_{Guid.NewGuid():N}");
        if (JournalEventHelpers.HasReparsePointInPath(finalArchive))
            return (false, PiperLoc("piperSymlinkBlockedMsg"));

        try
        {
            progress?.Report(PiperLoc("piperDownloadingEngineMsg"));
            var (ok, err) = await DownloadFileAtomicallyAsync(archiveUrl, tempArchive, finalArchive, minBytes: 2_000_000, MaxZipDownloadBytes, ct).ConfigureAwait(false);
            if (!ok)
                return (false, err);

            StopDaemonProc();
            progress?.Report(PiperLoc("piperExtractingEngineMsg"));
            await Task.Run(() =>
            {
                Directory.CreateDirectory(stagingDir);
                if (isWindows)
                    AudioPlaybackHelper.ExtractZipSafely(finalArchive, stagingDir, MaxZipEntries, MaxZipUncompressedBytes);
                else
                    ExtractTarGzSafely(finalArchive, stagingDir, MaxZipEntries, MaxZipUncompressedBytes);
                AudioPlaybackHelper.MergeDirectoryContents(stagingDir, BaseDirectory);
                if (!isWindows)
                {
                    string binPath = Path.Combine(BaseDirectory, "piper", "piper");
                    if (!File.Exists(binPath))
                        binPath = Path.Combine(BaseDirectory, "piper");
                    if (File.Exists(binPath) && !OperatingSystem.IsWindows())
                    {
                        try
                        {
                            File.SetUnixFileMode(binPath,
                                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                        }
                        catch { }
                    }
                }
            }, ct).ConfigureAwait(false);
            try { File.Delete(finalArchive); } catch { }

            _cachedExePath = null;
            Volatile.Write(ref _lastMissingExeCheckTick, 0);

            if (!IsEngineInstalled())
                return (false, PiperLocFmt("piperExeMissingFmt", PiperExecutableName));

            return (true, PiperLoc("piperInstalledMsg"));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try { if (File.Exists(tempArchive)) File.Delete(tempArchive); } catch { }
            try { if (File.Exists(finalArchive)) File.Delete(finalArchive); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tempArchive)) File.Delete(tempArchive); } catch { }
            try { if (File.Exists(finalArchive)) File.Delete(finalArchive); } catch { }
            AppDiagnosticsLogger.Warn("PiperTTS", $"Engine installation failed: {ex.Message}");
            return (false, PiperLocFmt("piperInstallErrorFmt", AppDiagnosticsLogger.SanitizeText(ex.Message)));
        }
        finally
        {
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Safely extracts a <c>.tar.gz</c> archive while defending against Tar-Slip path traversal,
    /// symlinks/hardlinks, excessive entry counts, and decompression bombs.
    /// </summary>
    internal static void ExtractTarGzSafely(string tarGzPath, string destinationDir, int maxEntries, long maxUncompressedBytes)
    {
        if (JournalEventHelpers.HasReparsePointInPath(tarGzPath))
            throw new IOException("Refusing to extract symbolic link TAR archive.");
        string destFull = Path.GetFullPath(destinationDir);
        if (JournalEventHelpers.HasReparsePointInPath(destFull))
            throw new IOException("TAR destination directory cannot traverse a symbolic link or reparse point.");
        if (!destFull.EndsWith(Path.DirectorySeparatorChar))
            destFull += Path.DirectorySeparatorChar;
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        using var fs = new FileStream(tarGzPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var tar = new TarReader(gz);

        int entryCount = 0;
        long totalBytes = 0;
        var deferredSymlinks = new List<(string TargetPath, string LinkName)>();
        var extractedRegularFiles = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            TarEntry? entry;
            while ((entry = tar.GetNextEntry(copyData: false)) is not null)
            {
                if (entry.EntryType is TarEntryType.GlobalExtendedAttributes or TarEntryType.ExtendedAttributes)
                    continue;

                if (++entryCount > maxEntries)
                    throw new InvalidDataException($"TAR archive exceeds maximum entry limit ({maxEntries}).");

                if (entry.EntryType == TarEntryType.HardLink)
                    throw new InvalidDataException($"TAR archive contains forbidden hard-link entry '{entry.Name}'.");

                string rawName = (entry.Name ?? "").Replace('\\', '/');
                if (string.IsNullOrWhiteSpace(rawName) || rawName.StartsWith('/') || rawName.Contains("..", StringComparison.Ordinal))
                    throw new InvalidDataException($"TAR archive contains unsafe entry path '{entry.Name}'.");

                string targetPath = Path.GetFullPath(Path.Combine(destFull, rawName));
                if (!targetPath.StartsWith(destFull, pathComparison))
                    throw new InvalidDataException($"TAR entry escapes destination directory: '{entry.Name}'.");

                if (entry.EntryType == TarEntryType.SymbolicLink)
                {
                    // Allow only intra-directory filename symlinks (needed for SONAME .so chains in piper_linux_x86_64.tar.gz).
                    string linkName = entry.LinkName ?? "";
                    if (string.IsNullOrWhiteSpace(linkName) ||
                        linkName.Contains('/') ||
                        linkName.Contains('\\') ||
                        linkName.Contains("..", StringComparison.Ordinal))
                    {
                        throw new InvalidDataException($"TAR archive contains forbidden symlink target '{linkName}' for '{entry.Name}'.");
                    }
                    string parentDir = Path.GetDirectoryName(targetPath) ?? destFull;
                    string resolvedTarget = Path.GetFullPath(Path.Combine(parentDir, linkName));
                    if (!resolvedTarget.StartsWith(destFull, pathComparison))
                        throw new InvalidDataException($"TAR symlink escapes destination directory: '{entry.Name}' -> '{linkName}'.");
                    deferredSymlinks.Add((targetPath, linkName));
                    continue;
                }

                if (entry.EntryType == TarEntryType.Directory)
                {
                    if (JournalEventHelpers.HasReparsePointInPath(targetPath))
                        throw new IOException($"Refusing to extract into reparse-point directory '{targetPath}'.");
                    Directory.CreateDirectory(targetPath);
                    continue;
                }

                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                    continue;

                if (entry.Length < 0 || entry.Length > maxUncompressedBytes - totalBytes)
                    throw new InvalidDataException("TAR archive exceeds maximum allowed uncompressed size.");

                string? parent = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(parent))
                {
                    if (JournalEventHelpers.HasReparsePointInPath(parent))
                        throw new IOException($"Refusing to extract into reparse-point directory '{parent}'.");
                    Directory.CreateDirectory(parent);
                }
                if (JournalEventHelpers.HasReparsePointInPath(targetPath))
                    throw new IOException($"Refusing to overwrite reparse-point file '{targetPath}'.");

                if (entry.DataStream is { } dataStream)
                {
                    using var outFs = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920);
                    int read;
                    while ((read = dataStream.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        totalBytes += read;
                        if (totalBytes > maxUncompressedBytes)
                            throw new InvalidDataException("TAR archive exceeded maximum allowed uncompressed size during extraction.");
                        outFs.Write(buffer, 0, read);
                    }
                }
                else
                {
                    using var emptyFs = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                }

                extractedRegularFiles.Add(targetPath);

                if (!OperatingSystem.IsWindows())
                {
                    bool isExec = (entry.Mode & UnixFileMode.UserExecute) != 0 ||
                                  string.Equals(Path.GetFileName(targetPath), "piper", StringComparison.Ordinal);
                    if (isExec)
                    {
                        try
                        {
                            File.SetUnixFileMode(targetPath,
                                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                        }
                        catch { }
                    }
                }
            }

            // Materialize deferred intra-directory symlinks only after all regular files exist.
            if (deferredSymlinks.Count > 0)
            {
                var symlinkMap = new Dictionary<string, string>(pathComparison == StringComparison.OrdinalIgnoreCase
                    ? StringComparer.OrdinalIgnoreCase
                    : StringComparer.Ordinal);
                foreach (var (linkPath, linkTarget) in deferredSymlinks)
                    symlinkMap[linkPath] = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(linkPath) ?? destFull, linkTarget));

                foreach (var (linkPath, linkTarget) in deferredSymlinks)
                {
                    string cursor = symlinkMap[linkPath];
                    int depth = 0;
                    while (symlinkMap.TryGetValue(cursor, out string? next))
                    {
                        if (++depth > 8)
                            throw new InvalidDataException($"TAR symlink chain too deep or cyclic for '{linkPath}'.");
                        cursor = next;
                    }
                    if (!extractedRegularFiles.Contains(cursor))
                        throw new InvalidDataException($"TAR symlink '{linkPath}' -> '{linkTarget}' does not resolve to an extracted regular file.");

                    string? linkParent = Path.GetDirectoryName(linkPath);
                    if (!string.IsNullOrEmpty(linkParent))
                    {
                        if (JournalEventHelpers.HasReparsePointInPath(linkParent))
                            throw new IOException($"Refusing to create symlink inside reparse-point directory '{linkParent}'.");
                        Directory.CreateDirectory(linkParent);
                    }
                    if (JournalEventHelpers.HasReparsePointInPath(linkPath))
                        throw new IOException($"Refusing to overwrite reparse-point file '{linkPath}'.");
                    if (File.Exists(linkPath))
                        File.Delete(linkPath);

                    if (!OperatingSystem.IsWindows())
                    {
                        File.CreateSymbolicLink(linkPath, linkTarget);
                    }
                    else
                    {
                        try
                        {
                            File.CreateSymbolicLink(linkPath, linkTarget);
                        }
                        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
                        {
                            // On non-elevated Windows without Developer Mode, copy the validated regular file target.
                            File.Copy(cursor, linkPath, overwrite: true);
                        }
                    }
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public async Task<(bool Success, string Message)> DownloadVoiceAsync(
        string voiceId,
        string interfaceLanguage,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (IsDisposed)
            return (false, "Piper TTS service is disposed.");

        var voice = ResolveVoice(voiceId, interfaceLanguage);
        if (voice is null)
            return (false, PiperLoc("piperVoiceNotFoundMsg"));

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        var opCt = linkedCts.Token;

        bool lockAcquired = false;
        try
        {
            await _downloadLock.WaitAsync(opCt).ConfigureAwait(false);
            lockAcquired = true;
            var (engOk, engMsg) = await EnsureEngineInstalledLockedAsync(progress, opCt).ConfigureAwait(false);
            if (!engOk)
                return (false, engMsg);

            if (IsVoiceInstalled(voice.Id))
                return (true, PiperLocFmt("piperVoiceAlreadyInstalledFmt", voice.DisplayName));

            return await DownloadVoiceCoreAsync(voice, progress, opCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsDisposed && !ct.IsCancellationRequested)
        {
            return (false, "Piper TTS service is disposed.");
        }
        finally
        {
            if (lockAcquired)
                try { _downloadLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    public async Task<(bool Success, string Message)> DownloadAllSixLanguagesPackAsync(
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (IsDisposed)
            return (false, "Piper TTS service is disposed.");

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        var opCt = linkedCts.Token;

        bool lockAcquired = false;
        try
        {
            await _downloadLock.WaitAsync(opCt).ConfigureAwait(false);
            lockAcquired = true;
            var (engOk, engMsg) = await EnsureEngineInstalledLockedAsync(progress, opCt).ConfigureAwait(false);
            if (!engOk)
                return (false, engMsg);

            var primaryVoices = Catalog.Where(static v => v.IsPrimaryForLanguage).ToList();
            int downloaded = 0;
            var errors = new List<string>();

            for (int i = 0; i < primaryVoices.Count; i++)
            {
                opCt.ThrowIfCancellationRequested();
                var voice = primaryVoices[i];
                if (IsVoiceInstalled(voice.Id))
                {
                    downloaded++;
                    continue;
                }

                progress?.Report($"({i + 1}/{primaryVoices.Count}) {voice.DisplayName}...");
                var (ok, msg) = await DownloadVoiceCoreAsync(voice, null, opCt).ConfigureAwait(false);
                if (ok)
                    downloaded++;
                else
                    errors.Add($"{voice.Language}: {msg}");
            }

            if (errors.Count == 0)
                return (true, PiperLocFmt("piperPackCompletedFmt", downloaded, primaryVoices.Count));

            return (downloaded > 0, PiperLocFmt("piperPackPartialFmt", downloaded, primaryVoices.Count, string.Join(" | ", errors)));
        }
        catch (OperationCanceledException) when (IsDisposed && !ct.IsCancellationRequested)
        {
            return (false, "Piper TTS service is disposed.");
        }
        finally
        {
            if (lockAcquired)
                try { _downloadLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task<(bool Success, string Message)> DownloadVoiceCoreAsync(
        PiperVoiceInfo voice,
        IProgress<string>? progress,
        CancellationToken ct)
    {
        if (JournalEventHelpers.HasReparsePointInPath(VoicesDirectory))
            return (false, PiperLoc("piperSymlinkBlockedMsg"));
        Directory.CreateDirectory(VoicesDirectory);
        string onnxPath = GetVoiceModelPath(voice.Id);
        string jsonPath = onnxPath + ".json";
        if (JournalEventHelpers.HasReparsePointInPath(onnxPath) || JournalEventHelpers.HasReparsePointInPath(jsonPath))
            return (false, PiperLoc("piperSymlinkBlockedMsg"));
        string onnxTempPath = $"{onnxPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.part";
        string jsonTempPath = $"{jsonPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.part";
        string onnxUrl = HuggingFaceVoicesBaseUrl + voice.HuggingFaceRelativePath;
        string jsonUrl = onnxUrl + ".json";

        progress?.Report(PiperLocFmt("piperDownloadingVoiceFmt", voice.DisplayName));
        var (okOnnx, errOnnx) = await DownloadFileAtomicallyAsync(onnxUrl, onnxTempPath, onnxPath, minBytes: 1_000_000, MaxOnnxDownloadBytes, ct).ConfigureAwait(false);
        if (!okOnnx)
            return (false, errOnnx);

        var (okJson, errJson) = await DownloadFileAtomicallyAsync(jsonUrl, jsonTempPath, jsonTempPath, minBytes: 100, MaxJsonDownloadBytes, ct).ConfigureAwait(false);
        if (!okJson)
            return (false, errJson);

        if (!ValidateAndSanitizeVoiceConfigJson(jsonTempPath))
        {
            try { File.Delete(jsonTempPath); } catch { }
            return (false, PiperLoc("piperInvalidVoiceJsonMsg"));
        }

        File.Move(jsonTempPath, jsonPath, overwrite: true);
        _sanitizedConfigs.TryAdd(jsonPath, 0);
        return (true, PiperLocFmt("piperVoiceInstalledFmt", voice.DisplayName));
    }

    private static bool ValidateAndSanitizeVoiceConfigJson(string jsonPath)
    {
        try
        {
            if (!File.Exists(jsonPath) || JournalEventHelpers.HasReparsePointInPath(jsonPath))
                return false;

            string raw = File.ReadAllText(jsonPath, Encoding.UTF8);
            var root = JsonNode.Parse(raw) as JsonObject;
            if (root is null)
                return false;

            if (root["phoneme_id_map"] is JsonObject map)
            {
                var invalidKeys = new List<string>();
                foreach (var kv in map)
                {
                    if (kv.Key.EnumerateRunes().Count() != 1)
                        invalidKeys.Add(kv.Key);
                }

                if (invalidKeys.Count > 0)
                {
                    foreach (string key in invalidKeys)
                        map.Remove(key);

                    JournalEventHelpers.AtomicWriteUtf8File(jsonPath, root.ToJsonString(IndentedUnsafeJsonOptions));
                }
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void SanitizeVoiceConfigJson(string jsonPath)
    {
        if (_sanitizedConfigs.ContainsKey(jsonPath))
            return;

        if (ValidateAndSanitizeVoiceConfigJson(jsonPath))
            _sanitizedConfigs.TryAdd(jsonPath, 0);
    }

    private static bool IsAllowedDownloadUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo))
            return false;
        if (IPAddress.TryParse(uri.Host, out _))
            return false;

        string host = uri.Host;
        return host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("huggingface.co", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".hf.co", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<HttpResponseMessage> GetWithValidatedRedirectsAsync(string url, CancellationToken ct)
    {
        string currentUrl = url;
        for (int redirectCount = 0; redirectCount < 6; redirectCount++)
        {
            if (!Uri.TryCreate(currentUrl, UriKind.Absolute, out var uri) || !IsAllowedDownloadUri(uri))
                throw new HttpRequestException($"Blocked untrusted Piper download URL: '{currentUrl}'.");

            var resp = await _httpClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int status = (int)resp.StatusCode;
            if (status is >= 300 and < 400 && resp.Headers.Location is { } location)
            {
                var nextUri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                resp.Dispose();
                if (!IsAllowedDownloadUri(nextUri))
                    throw new HttpRequestException($"Blocked untrusted Piper redirect target: '{nextUri}'.");
                currentUrl = nextUri.AbsoluteUri;
                continue;
            }
            return resp;
        }
        throw new HttpRequestException("Too many redirects while downloading Piper resource.");
    }

    private async Task<(bool Success, string Error)> DownloadFileAtomicallyAsync(
        string url,
        string tempPath,
        string finalPath,
        long minBytes,
        long maxBytes,
        CancellationToken ct)
    {
        try
        {
            if (JournalEventHelpers.HasReparsePointInPath(tempPath) || JournalEventHelpers.HasReparsePointInPath(finalPath))
                return (false, PiperLoc("piperSymlinkWriteBlockedMsg"));

            using var resp = await GetWithValidatedRedirectsAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return (false, PiperLocFmt("piperServerUnavailableFmt", (int)resp.StatusCode));

            long? expectedLength = resp.Content.Headers.ContentLength;
            if (expectedLength > maxBytes)
                return (false, PiperLoc("piperFileTooLargeMsg"));

            byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
            using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            try
            {
                long totalRead = 0;
                await using (var remote = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var local = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    while (true)
                    {
                        readCts.CancelAfter(TimeSpan.FromSeconds(30));
                        int read = await remote.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                        readCts.CancelAfter(Timeout.InfiniteTimeSpan);
                        if (read <= 0)
                            break;
                        totalRead += read;
                        if (totalRead > maxBytes)
                            throw new IOException("Downloaded file exceeds maximum allowed size.");
                        await local.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                    }
                    await local.FlushAsync(ct).ConfigureAwait(false);
                    local.Flush(flushToDisk: true);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }

            long size = new FileInfo(tempPath).Length;
            if (size < minBytes || size > maxBytes || (expectedLength is > 0 && size != expectedLength.Value))
            {
                try { File.Delete(tempPath); } catch { }
                return (false, PiperLoc("piperFileCorruptMsg"));
            }

            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(tempPath, finalPath, pathComparison))
                File.Move(tempPath, finalPath, overwrite: true);
            return (true, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            AppDiagnosticsLogger.Warn("PiperTTS", $"File download failed for '{url}': {ex.Message}");
            return (false, ex.Message);
        }
    }

    public async Task<byte[]?> TrySynthesizeWavAsync(
        string text,
        string configuredVoiceId,
        string interfaceLanguage,
        int speechRate,
        CancellationToken ct)
    {
        if (IsDisposed || string.IsNullOrWhiteSpace(text))
            return null;

        string? exe = FindPiperExecutable();
        if (exe is null)
        {
            LastError = PiperLoc("piperNotInstalledMsg");
            return null;
        }

        var voice = ResolveVoice(configuredVoiceId, interfaceLanguage);
        if (voice is null || !IsVoiceInstalled(voice.Id))
        {
            string lang = string.IsNullOrWhiteSpace(interfaceLanguage) ? UiLanguage : interfaceLanguage;
            LastError = string.Format(CultureInfo.InvariantCulture, SettingsTranslations.ForLanguage(lang)["piperVoiceNotDownloadedPromptFmt"], voice?.DisplayName ?? configuredVoiceId);
            return null;
        }

        string modelPath = GetVoiceModelPath(voice.Id);
        string exeDir = Path.GetDirectoryName(exe) ?? BaseDirectory;
        string espeakCandidate = Path.Combine(exeDir, "espeak-ng-data");
        string? espeakDir = Directory.Exists(espeakCandidate) ? espeakCandidate : null;
        // SpeechRate [-5..5] -> exponential length_scale [~2.00..~0.50] matching Windows SAPI -5..+5
        int clampedRate = Math.Clamp(speechRate, -5, 5);
        double lengthScale = Math.Clamp(Math.Pow(0.87, clampedRate), 0.50, 2.00);
        string cleanLine = text.Replace("\r", " ").Replace("\n", " ").Trim();
        string daemonWav = Path.Combine(Path.GetTempPath(), $"hudnopy_piper_{Guid.NewGuid():N}.wav");
        string? oneShotWav = null;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        var synthCt = linkedCts.Token;

        bool lockAcquired = false;
        try
        {
            await _synthLock.WaitAsync(synthCt).ConfigureAwait(false);
            lockAcquired = true;

            LastError = "";
            if (IsDisposed)
                return null;

            // Fast path: persistent warm piper.exe daemon with ONNX model kept in RAM (~100-150 ms per sentence)
            byte[]? daemonBytes = await TrySynthesizeWithDaemonAsync(exe, exeDir, modelPath, espeakDir, lengthScale, cleanLine, daemonWav, synthCt).ConfigureAwait(false);
            if (daemonBytes is { Length: > 44 })
                return daemonBytes;
            if (daemonBytes is not null)
                StopDaemonProc();

            if (IsDisposed)
                return null;

            // Safe fallback: one-shot piper.exe invocation with a fresh temp path so handle tear-down cannot collide
            oneShotWav = Path.Combine(Path.GetTempPath(), $"hudnopy_piper_{Guid.NewGuid():N}.wav");
            return await TrySynthesizeOneShotAsync(exe, exeDir, modelPath, espeakDir, lengthScale, cleanLine, oneShotWav, synthCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsDisposed && !ct.IsCancellationRequested)
        {
            return null;
        }
        finally
        {
            if (lockAcquired)
            {
                if (IsDisposed)
                    StopDaemonProc();
                try { _synthLock.Release(); } catch (ObjectDisposedException) { }
            }
            try { if (File.Exists(daemonWav)) File.Delete(daemonWav); } catch { }
            try { if (oneShotWav is not null && File.Exists(oneShotWav)) File.Delete(oneShotWav); } catch { }
        }
    }

    private async Task<byte[]?> TrySynthesizeWithDaemonAsync(
        string exe,
        string exeDir,
        string modelPath,
        string? espeakDir,
        double lengthScale,
        string cleanLine,
        string tempWav,
        CancellationToken ct)
    {
        string scaleStr = lengthScale.ToString("0.00", CultureInfo.InvariantCulture);
        string desiredKey = $"{exe}|{modelPath}|{scaleStr}";

        try
        {
            if (IsDisposed)
                return null;

            Process? procToUse;
            bool needStart;
            lock (_daemonProcLock)
            {
                needStart = _daemonProcess is null || _daemonProcess.HasExited || !string.Equals(_daemonKey, desiredKey, StringComparison.OrdinalIgnoreCase);
                procToUse = needStart ? null : _daemonProcess;
            }

            if (needStart)
            {
                StopDaemonProc();
                SanitizeVoiceConfigJson(modelPath + ".json");

                var proc = Process.Start(CreatePiperStartInfo(exe, exeDir, modelPath, espeakDir, scaleStr, jsonInput: true, outputWavPath: null));
                if (proc is null)
                    return null;

                lock (_daemonProcLock)
                {
                    if (IsDisposed)
                    {
                        try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
                        try { proc.Dispose(); } catch { }
                        return null;
                    }
                    _daemonProcess = proc;
                    _daemonKey = desiredKey;
                    procToUse = proc;
                }

                // Drain stderr asynchronously so the pipe buffer never stalls piper.exe
                proc.BeginErrorReadLine();
            }

            if (procToUse is null)
                return null;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(12));

            string jsonLine = BuildDaemonRequestJsonLine(cleanLine, tempWav);
            await procToUse.StandardInput.WriteLineAsync(jsonLine.AsMemory(), timeoutCts.Token).ConfigureAwait(false);
            await procToUse.StandardInput.FlushAsync(timeoutCts.Token).ConfigureAwait(false);

            string expectedFileName = Path.GetFileName(tempWav);
            while (true)
            {
                string? outLine = await procToUse.StandardOutput.ReadLineAsync(timeoutCts.Token).ConfigureAwait(false);
                if (outLine is null)
                {
                    StopDaemonProc();
                    return null;
                }
                string trimmed = outLine.Trim();
                if (trimmed.Equals(tempWav, StringComparison.OrdinalIgnoreCase) ||
                    (Path.GetFileName(trimmed).Equals(expectedFileName, StringComparison.OrdinalIgnoreCase) && File.Exists(tempWav)))
                    break;
            }

            if (!File.Exists(tempWav))
                return null;

            return await File.ReadAllBytesAsync(tempWav, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            StopDaemonProc();
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("PiperTTS", $"Daemon synthesis failed, falling back to one-shot: {ex.Message}");
            StopDaemonProc();
            return null;
        }
    }

    private async Task<byte[]?> TrySynthesizeOneShotAsync(
        string exe,
        string exeDir,
        string modelPath,
        string? espeakDir,
        double lengthScale,
        string cleanLine,
        string tempWav,
        CancellationToken ct)
    {
        Process? proc = null;
        try
        {
            SanitizeVoiceConfigJson(modelPath + ".json");
            string scaleStr = lengthScale.ToString("0.00", CultureInfo.InvariantCulture);
            proc = Process.Start(CreatePiperStartInfo(exe, exeDir, modelPath, espeakDir, scaleStr, jsonInput: false, outputWavPath: tempWav));
            if (proc is null)
            {
                LastError = PiperLoc("piperStartFailedMsg");
                return null;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));

            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);

            try
            {
                await proc.StandardInput.WriteAsync((cleanLine + "\n").AsMemory(), timeoutCts.Token).ConfigureAwait(false);
                await proc.StandardInput.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
                proc.StandardInput.Close();

                await Task.WhenAll(proc.WaitForExitAsync(timeoutCts.Token), stdoutTask, stderrTask).ConfigureAwait(false);
            }
            catch
            {
                // Observe any faulted/canceled sibling stream tasks to prevent UnobservedTaskException
                _ = stdoutTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                _ = stderrTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                throw;
            }
            string stderr = await stderrTask.ConfigureAwait(false);
            _ = await stdoutTask.ConfigureAwait(false);

            if (proc.ExitCode != 0 || !File.Exists(tempWav))
            {
                LastError = PiperLocFmt("piperProcessErrorFmt", proc.ExitCode, string.IsNullOrWhiteSpace(stderr) ? PiperLoc("piperNoOutputLabel") : stderr.Trim());
                return null;
            }

            byte[] bytes = await File.ReadAllBytesAsync(tempWav, ct).ConfigureAwait(false);
            if (bytes.Length <= 44)
            {
                LastError = PiperLoc("piperEmptyAudioMsg");
                return null;
            }
            return bytes;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
            LastError = PiperLocFmt("piperExceptionFmt", AppDiagnosticsLogger.SanitizeText(ex.Message));
            return null;
        }
        finally
        {
            if (proc is not null)
            {
                try
                {
                    if (!proc.HasExited)
                    {
                        try { proc.Kill(entireProcessTree: true); } catch { }
                        try { proc.WaitForExit(300); } catch { }
                    }
                }
                catch { }
                try { proc.Dispose(); } catch { }
            }
        }
    }

    private static ProcessStartInfo CreatePiperStartInfo(
        string exe,
        string exeDir,
        string modelPath,
        string? espeakDir,
        string scaleStr,
        bool jsonInput,
        string? outputWavPath)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = exeDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8NoBom,
            StandardOutputEncoding = Utf8NoBom,
            StandardErrorEncoding = Utf8NoBom,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("--model");
        psi.ArgumentList.Add(modelPath);
        if (!string.IsNullOrWhiteSpace(espeakDir))
        {
            psi.ArgumentList.Add("--espeak_data");
            psi.ArgumentList.Add(espeakDir);
        }
        psi.ArgumentList.Add("--length_scale");
        psi.ArgumentList.Add(scaleStr);
        if (jsonInput)
        {
            psi.ArgumentList.Add("--json-input");
        }
        else if (!string.IsNullOrWhiteSpace(outputWavPath))
        {
            psi.ArgumentList.Add("--output_file");
            psi.ArgumentList.Add(outputWavPath);
        }
        if (!OperatingSystem.IsWindows())
        {
            string? existingLd = Environment.GetEnvironmentVariable("LD_LIBRARY_PATH");
            psi.Environment["LD_LIBRARY_PATH"] = string.IsNullOrWhiteSpace(existingLd)
                ? exeDir
                : $"{exeDir}:{existingLd}";
        }
        return psi;
    }

    private static string BuildDaemonRequestJsonLine(string text, string outputFile)
    {
        var buffer = new ArrayBufferWriter<byte>(Math.Max(128, text.Length + outputFile.Length + 48));
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("text", text);
            writer.WriteString("output_file", outputFile);
            writer.WriteEndObject();
        }
        return Utf8NoBom.GetString(buffer.WrittenSpan);
    }

    private void StopDaemonProc()
    {
        Process? dead;
        lock (_daemonProcLock)
        {
            dead = _daemonProcess;
            _daemonProcess = null;
            _daemonKey = "";
        }
        if (dead is null)
            return;
        try
        {
            if (!dead.HasExited)
            {
                try { dead.StandardInput.Close(); } catch { }
                if (!dead.WaitForExit(300))
                {
                    dead.Kill(entireProcessTree: true);
                    dead.WaitForExit(500);
                }
            }
        }
        catch { }
        try { dead.Dispose(); } catch { }
    }

    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        bool locked = false;
        try { locked = _synthLock.Wait(500); } catch (ObjectDisposedException) { }
        if (locked)
        {
            try
            {
                StopDaemonProc();
            }
            finally
            {
                try { _synthLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
        else
        {
            Process? dead;
            lock (_daemonProcLock)
            {
                dead = _daemonProcess;
                _daemonProcess = null;
                _daemonKey = "";
            }
            if (dead is not null)
            {
                try
                {
                    if (!dead.HasExited)
                    {
                        dead.Kill(entireProcessTree: true);
                        dead.WaitForExit(300);
                    }
                }
                catch { }
                try { dead.Dispose(); } catch { }
            }
        }
        _httpClient.Dispose();
    }
}
