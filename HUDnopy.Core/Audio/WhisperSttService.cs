// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Audio/WhisperSttService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Cross-platform in-process Whisper.net offline speech-to-text engine
//              manager with GGML model downloads and 6-language Elite prompts.
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
using Whisper.net;
using Whisper.net.LibraryLoader;

namespace HUDnopy.Services;

/// <summary>
/// Metadata for an offline Whisper GGML model downloadable on demand.
/// </summary>
public sealed record WhisperModelInfo(
    string Id,
    string DisplayName,
    string FileName,
    string DownloadUrl,
    int ApproximateSizeMb);

/// <summary>
/// Manages cross-platform in-process offline Whisper transcription (Windows and Linux) via
/// <c>Whisper.net</c> and on-demand GGML model downloads under <c>whisper/models/</c>.
/// Keeps the active <see cref="WhisperFactory"/> warm in memory for low-latency inference and
/// guards native disposal strictly behind the inference lock so concurrent calls can never crash.
/// </summary>
public sealed partial class WhisperSttService : IDisposable
{
    public static readonly IReadOnlyList<WhisperModelInfo> Catalog = new[]
    {
        new WhisperModelInfo(
            "tiny",
            "Whisper Tiny (~75 MB · Fastest, multilingual)",
            "ggml-tiny.bin",
            "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-tiny.bin",
            75),
        new WhisperModelInfo(
            "base",
            "Whisper Base (~142 MB · Balanced accuracy, multilingual)",
            "ggml-base.bin",
            "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-base.bin",
            142),
        new WhisperModelInfo(
            "small",
            "Whisper Small Q5 (~190 MB · High accuracy, 6 languages)",
            "ggml-small-q5_1.bin",
            "https://huggingface.co/ggerganov/whisper.cpp/resolve/main/ggml-small-q5_1.bin",
            190)
    };

    private const long MaxModelDownloadBytes = 600L * 1024 * 1024;
    private const long MinVulkanBinaryBytes = 16L * 1024;
    private const long MaxVulkanFileBytes = 80L * 1024 * 1024;
    private const long MaxVulkanTotalExtractedBytes = 100L * 1024 * 1024;
    private const long MinVulkanNupkgBytes = 5L * 1024 * 1024;
    private const long MaxVulkanNupkgBytes = 100L * 1024 * 1024;
    private const int TargetSampleRate = 16000;
    private const int MaxAudioSamples16k = TargetSampleRate * 60; // 60 s cap

    private static readonly Lock NativeLoaderLock = new();
    private static readonly char[] TranscriptWhitespaceChars = ['\r', '\n', '\t', ' '];
    private static int _vulkanLoaderCacheState = -1; // -1 unknown, 0 unavailable, 1 available

    private static readonly string[] WinX64VulkanFiles =
    [
        "ggml-base-whisper.dll",
        "ggml-cpu-whisper.dll",
        "ggml-vulkan-whisper.dll",
        "ggml-whisper.dll",
        "whisper.dll"
    ];

    private static readonly string[] LinuxVulkanFiles =
    [
        "libggml-base-whisper.so",
        "libggml-cpu-whisper.so",
        "libggml-vulkan-whisper.so",
        "libggml-whisper.so",
        "libwhisper.so"
    ];

    private readonly string _rootDir;
    private readonly Func<string>? _getLanguage;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _installLock = new(1, 1);
    private readonly SemaphoreSlim _inferenceLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private WhisperFactory? _cachedFactory;
    private string _loadedModelId = "";
    private bool _loadedUseGpu;
    private int _vulkanSessionDisabled;
    private sealed record ModelInstalledCacheEntry(string ModelId, bool Installed, long ExpiresTick);
    private sealed record VulkanInstalledCacheEntry(string Rid, bool Installed, long ExpiresTick);
    private ModelInstalledCacheEntry? _modelCheckCache;
    private VulkanInstalledCacheEntry? _vulkanCheckCache;
    private int _evictRequested;
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;
    public bool IsVulkanSessionFallbackActive => Volatile.Read(ref _vulkanSessionDisabled) != 0;

    [GeneratedRegex(@"\[[^\]]*\]|\([^\)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex BracketNoiseRegex();

    public WhisperSttService(string? customRootDir = null, Func<string>? getLanguage = null)
    {
        _rootDir = string.IsNullOrWhiteSpace(customRootDir)
            ? HttpClientHeaderDefaults.GetLocalDataPath("whisper")
            : customRootDir;
        _getLanguage = getLanguage;
        _http = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromMinutes(5), allowAutoRedirect: false);
    }

    private string Loc(string key) =>
        SettingsTranslations.ForLanguage(_getLanguage?.Invoke() ?? "en-GB")[key];

    private string LocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, Loc(key), args);

    public string GetModelPath(string modelId)
    {
        var info = ResolveModel(modelId);
        return Path.Combine(_rootDir, "models", info.FileName);
    }

    /// <summary>
    /// Returns <c>true</c> because the cross-platform <c>Whisper.net</c> native CPU runtime ships with HUDnopy.
    /// </summary>
    public bool IsEngineInstalled() => true;

    /// <summary>
    /// Returns the exact <c>Whisper.net</c> package version used to fetch a matching Vulkan runtime.
    /// </summary>
    public static string GetWhisperPackageVersion()
    {
        var asm = typeof(WhisperFactory).Assembly;
        string? infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plusIdx = infoVer.IndexOf('+', StringComparison.Ordinal);
            string clean = (plusIdx >= 0 ? infoVer[..plusIdx] : infoVer).Trim();
            if (clean.Length > 0)
                return clean;
        }
        return asm.GetName().Version?.ToString(3) ?? "1.9.6";
    }

    internal static string? GetCurrentVulkanRid()
    {
        if (OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64)
            return "win-x64";
        if (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.X64)
            return "linux-x64";
        if (OperatingSystem.IsLinux() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64)
            return "linux-arm64";
        return null;
    }

    internal static string[] GetExpectedVulkanFiles(string? rid) =>
        rid switch
        {
            "win-x64" => WinX64VulkanFiles,
            "linux-x64" or "linux-arm64" => LinuxVulkanFiles,
            _ => Array.Empty<string>()
        };

    internal static string BuildVulkanPackageDownloadUrl(string version)
    {
        string v = (version ?? "").Trim().ToLowerInvariant();
        if (v.Length == 0 || v.Contains("..", StringComparison.Ordinal) ||
            !v.All(static c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-'))
        {
            throw new ArgumentException($"Invalid Whisper package version: '{version}'.", nameof(version));
        }
        return $"https://api.nuget.org/v3-flatcontainer/whisper.net.runtime.vulkan/{v}/whisper.net.runtime.vulkan.{v}.nupkg";
    }

    /// <summary>
    /// Returns the versioned directory containing the on-demand Vulkan <c>runtimes/</c> tree.
    /// </summary>
    public string GetVulkanRuntimeBaseDirectory() =>
        Path.Combine(_rootDir, "vulkan", GetWhisperPackageVersion());

    /// <summary>
    /// Returns the target directory holding the extracted Vulkan native libraries for the active or given RID.
    /// </summary>
    public string GetVulkanRuntimeDirectory(string? rid = null)
    {
        string resolvedRid = rid ?? GetCurrentVulkanRid() ?? "";
        return Path.Combine(GetVulkanRuntimeBaseDirectory(), "runtimes", "vulkan", resolvedRid);
    }

    /// <summary>
    /// Returns the sentinel path passed to <see cref="RuntimeOptions.LibraryPath"/> so
    /// <c>Whisper.net</c>'s <c>NativeLibraryLoader</c> resolves <c>{baseDir}/runtimes/vulkan/{rid}/</c>.
    /// </summary>
    public string GetVulkanLibraryProbePath() =>
        Path.Combine(GetVulkanRuntimeBaseDirectory(), "Whisper.net.dll");

    public bool IsVulkanSupportedPlatform => GetCurrentVulkanRid() is not null;

    public RuntimeLibrary? ActiveLoadedBackend => RuntimeOptions.LoadedLibrary;

    public bool NeedsRestartToActivateVulkan(bool useGpuVulkan) =>
        useGpuVulkan &&
        IsVulkanRuntimeInstalled() &&
        RuntimeOptions.LoadedLibrary is RuntimeLibrary loaded &&
        loaded != RuntimeLibrary.Vulkan;

    /// <summary>
    /// Probes whether the operating system Vulkan loader library is present without leaking native handles.
    /// </summary>
    public static bool IsVulkanLoaderAvailable()
    {
        int state = Volatile.Read(ref _vulkanLoaderCacheState);
        if (state >= 0)
            return state == 1;

        bool available = false;
        string loaderName = OperatingSystem.IsWindows() ? "vulkan-1.dll" : "libvulkan.so.1";
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
        {
            IntPtr handle = IntPtr.Zero;
            try
            {
                if (NativeLibrary.TryLoad(loaderName, out handle) && handle != IntPtr.Zero)
                    available = true;
            }
            catch
            {
                available = false;
            }
            finally
            {
                if (handle != IntPtr.Zero)
                    try { NativeLibrary.Free(handle); } catch { }
            }
        }

        Volatile.Write(ref _vulkanLoaderCacheState, available ? 1 : 0);
        return available;
    }

    public bool IsVulkanRuntimeInstalled(string? ridOverride = null)
    {
        string? rid = ridOverride ?? GetCurrentVulkanRid();
        string[] expected = GetExpectedVulkanFiles(rid);
        if (string.IsNullOrEmpty(rid) || expected.Length == 0)
            return false;

        bool useCache = ridOverride is null;
        long now = Environment.TickCount64;
        if (useCache)
        {
            var cached = Volatile.Read(ref _vulkanCheckCache);
            if (cached is not null && now < cached.ExpiresTick && string.Equals(cached.Rid, rid, StringComparison.OrdinalIgnoreCase))
                return cached.Installed;
        }

        bool installed = CheckVulkanFilesOnDisk(rid, expected);
        if (useCache)
            Volatile.Write(ref _vulkanCheckCache, new VulkanInstalledCacheEntry(rid, installed, now + 5000));
        return installed;
    }

    private bool CheckVulkanFilesOnDisk(string rid, string[] expected)
    {
        try
        {
            string baseDir = GetVulkanRuntimeBaseDirectory();
            string ridDir = Path.Combine(baseDir, "runtimes", "vulkan", rid);
            if (JournalEventHelpers.HasReparsePointInPath(ridDir) ||
                !Directory.Exists(ridDir))
            {
                return false;
            }

            foreach (string file in expected)
            {
                string fullPath = Path.Combine(ridDir, file);
                if (!File.Exists(fullPath) || JournalEventHelpers.HasReparsePointInPath(fullPath))
                    return false;
                if (new FileInfo(fullPath).Length < MinVulkanBinaryBytes)
                    return false;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private void InvalidateVulkanInstalledCache() => Volatile.Write(ref _vulkanCheckCache, null);

    public bool IsModelInstalled(string modelId)
    {
        string normalized = ResolveModel(modelId).Id;
        long now = Environment.TickCount64;
        var cached = Volatile.Read(ref _modelCheckCache);
        if (cached is not null && now < cached.ExpiresTick && string.Equals(cached.ModelId, normalized, StringComparison.OrdinalIgnoreCase))
            return cached.Installed;

        string path = GetModelPath(normalized);
        bool installed = IsValidGgmlModelFile(path, minBytes: 1_000_000);
        Volatile.Write(ref _modelCheckCache, new ModelInstalledCacheEntry(normalized, installed, now + 5000));
        return installed;
    }

    private void InvalidateModelInstalledCache() => Volatile.Write(ref _modelCheckCache, null);

    private static bool IsValidGgmlModelFile(string path, long minBytes)
    {
        try
        {
            if (!File.Exists(path) || JournalEventHelpers.HasReparsePointInPath(path))
                return false;
            var fi = new FileInfo(path);
            if (fi.Length < minBytes)
                return false;
            Span<byte> magic = stackalloc byte[4];
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Read(magic) != 4)
                return false;
            uint hdr = BitConverter.ToUInt32(magic);
            // Accept standard ggml ('lmgg'), ggmf ('fmgg'), or ggjt ('tjgg') magic headers.
            return hdr is 0x67676d6c or 0x67676d66 or 0x67676a74;
        }
        catch
        {
            return false;
        }
    }

    public static WhisperModelInfo ResolveModel(string? modelId) =>
        Catalog.FirstOrDefault(m => string.Equals(m.Id, modelId, StringComparison.OrdinalIgnoreCase)) ?? Catalog[0];

    /// <summary>
    /// Releases the cached in-memory <see cref="WhisperFactory"/> to free RAM (e.g., on model switch or disable).
    /// Defers disposal safely if an inference call currently holds the native context.
    /// </summary>
    public void StopResidentServer()
    {
        InvalidateModelInstalledCache();
        Volatile.Write(ref _evictRequested, 1);
        bool acquired = false;
        try { acquired = _inferenceLock.Wait(250); } catch (ObjectDisposedException) { return; }
        if (acquired)
        {
            try
            {
                DisposeCachedFactoryLocked();
            }
            finally
            {
                try { _inferenceLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private void DisposeCachedFactoryLocked()
    {
        Volatile.Write(ref _evictRequested, 0);
        WhisperFactory? factory = _cachedFactory;
        _cachedFactory = null;
        _loadedModelId = "";
        _loadedUseGpu = false;
        if (factory is not null)
        {
            try { factory.Dispose(); } catch { }
        }
    }

    internal static (bool TryVulkan, string? LibraryPath, List<RuntimeLibrary> Order) ResolveRuntimeSelection(
        bool useGpuVulkan,
        bool vulkanInstalled,
        bool vulkanLoaderAvailable,
        bool vulkanSessionDisabled,
        RuntimeLibrary? alreadyLoaded,
        string probePath)
    {
        bool canUseVulkan = useGpuVulkan &&
                            vulkanInstalled &&
                            vulkanLoaderAvailable &&
                            !vulkanSessionDisabled &&
                            (alreadyLoaded is null || alreadyLoaded == RuntimeLibrary.Vulkan);
        return canUseVulkan
            ? (true, probePath, [RuntimeLibrary.Vulkan, RuntimeLibrary.Cpu])
            : (false, null, [RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx]);
    }

    /// <summary>
    /// Downloads the requested GGML model atomically (cross-platform: Windows and Linux).
    /// </summary>
    public async Task<(bool Success, string Message)> EnsureInstalledAsync(
        string modelId,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (IsDisposed)
            return (false, "Whisper service is disposed.");

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        var opCt = linkedCts.Token;

        bool lockAcquired = false;
        try
        {
            await _installLock.WaitAsync(opCt).ConfigureAwait(false);
            lockAcquired = true;

            string modelsDir = Path.Combine(_rootDir, "models");
            if (JournalEventHelpers.HasReparsePointInPath(modelsDir))
                throw new IOException("Whisper model directory cannot traverse a symbolic link or reparse point.");
            Directory.CreateDirectory(_rootDir);
            Directory.CreateDirectory(modelsDir);

            var model = ResolveModel(modelId);
            string modelPath = GetModelPath(model.Id);
            if (JournalEventHelpers.HasReparsePointInPath(modelPath))
                throw new IOException("Whisper model path cannot be a symbolic link or reparse point.");
            if (!IsModelInstalled(model.Id))
            {
                progress?.Report($"Downloading {model.FileName} (~{model.ApproximateSizeMb} MB)...");
                string tmpPath = $"{modelPath}.{Environment.ProcessId}.{Guid.NewGuid():N}.part";
                if (JournalEventHelpers.HasReparsePointInPath(tmpPath))
                    throw new IOException("Whisper temporary model path cannot be a symbolic link or reparse point.");
                try
                {
                    await DownloadFileAsync(model.DownloadUrl, tmpPath, minBytes: 1_000_000, MaxModelDownloadBytes, IsAllowedModelDownloadUri, progress, model.FileName, opCt).ConfigureAwait(false);
                    if (!IsValidGgmlModelFile(tmpPath, minBytes: 1_000_000))
                        throw new InvalidDataException("Downloaded GGML model file failed header integrity verification.");
                    File.Move(tmpPath, modelPath, overwrite: true);
                    InvalidateModelInstalledCache();
                }
                catch
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    throw;
                }
            }

            if (!IsModelInstalled(model.Id))
                return (false, Loc("whisperInstallIncompleteMsg"));

            return (true, LocFmt("whisperOfflineReadyFmt", model.Id));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (IsDisposed)
        {
            return (false, "Whisper service is disposed.");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("WhisperSttService", $"Install failed: {ex.Message}");
            return (false, LocFmt("whisperInstallErrorFmt", AppDiagnosticsLogger.SanitizeText(ex.Message)));
        }
        finally
        {
            if (lockAcquired)
                try { _installLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Downloads and extracts the matching <c>Whisper.net.Runtime.Vulkan</c> binaries for the current OS/architecture
    /// on demand from <c>api.nuget.org</c> without inflating release packages for CPU-only users.
    /// </summary>
    public async Task<(bool Success, string Message)> EnsureVulkanRuntimeInstalledAsync(
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (IsDisposed)
            return (false, "Whisper service is disposed.");

        string? rid = GetCurrentVulkanRid();
        if (rid is null)
            return (false, Loc("whisperVulkanUnsupportedMsg"));

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        var opCt = linkedCts.Token;

        bool lockAcquired = false;
        string? tmpNupkg = null;
        try
        {
            await _installLock.WaitAsync(opCt).ConfigureAwait(false);
            lockAcquired = true;

            if (JournalEventHelpers.HasReparsePointInPath(_rootDir))
                return (false, Loc("whisperSymlinkBlockedMsg"));

            if (IsVulkanRuntimeInstalled())
            {
                string loaderNote = IsVulkanLoaderAvailable()
                    ? ""
                    : " System Vulkan loader not detected; CPU fallback will be used until GPU drivers/Vulkan loader are installed.";
                string readyNote = RuntimeOptions.LoadedLibrary is RuntimeLibrary loaded && loaded != RuntimeLibrary.Vulkan
                    ? $"Whisper Vulkan runtime ready ({rid}). Restart HUDnopy to activate GPU acceleration.{loaderNote}"
                    : $"Whisper Vulkan runtime ready ({rid}).{loaderNote}";
                return (true, readyNote);
            }

            string version = GetWhisperPackageVersion();
            string baseDir = GetVulkanRuntimeBaseDirectory();
            string targetDir = GetVulkanRuntimeDirectory(rid);
            if (JournalEventHelpers.HasReparsePointInPath(targetDir))
                return (false, Loc("whisperSymlinkBlockedMsg"));

            Directory.CreateDirectory(baseDir);
            string url = BuildVulkanPackageDownloadUrl(version);
            string label = $"Whisper.net.Runtime.Vulkan {version}";
            tmpNupkg = Path.Combine(baseDir, $"vulkan-runtime.{Environment.ProcessId}.{Guid.NewGuid():N}.nupkg.part");

            progress?.Report($"Downloading {label} (~37 MB)...");
            await DownloadFileAsync(
                url,
                tmpNupkg,
                minBytes: MinVulkanNupkgBytes,
                maxBytes: MaxVulkanNupkgBytes,
                hostValidator: IsAllowedVulkanDownloadUri,
                progress: progress,
                label: label,
                ct: opCt).ConfigureAwait(false);

            progress?.Report(LocFmt("whisperVulkanExtractingFmt", rid));
            ExtractVulkanRuntimeFromNupkg(tmpNupkg, targetDir, rid);
            InvalidateVulkanInstalledCache();
            PruneOldVulkanRuntimeVersions(version);

            if (!IsVulkanRuntimeInstalled())
                return (false, Loc("whisperVulkanIncompleteMsg"));

            string suffix = RuntimeOptions.LoadedLibrary is RuntimeLibrary active && active != RuntimeLibrary.Vulkan
                ? Loc("whisperVulkanRestartSuffix")
                : "";
            if (!IsVulkanLoaderAvailable())
                suffix += Loc("whisperVulkanNoLoaderSuffix");
            return (true, LocFmt("whisperVulkanReadyFmt", version, rid, suffix));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (IsDisposed)
        {
            return (false, "Whisper service is disposed.");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("WhisperSttService", $"Vulkan runtime install failed: {ex.Message}");
            return (false, LocFmt("whisperVulkanErrorFmt", AppDiagnosticsLogger.SanitizeText(ex.Message)));
        }
        finally
        {
            if (tmpNupkg is not null)
                try { if (File.Exists(tmpNupkg)) File.Delete(tmpNupkg); } catch { }
            if (lockAcquired)
                try { _installLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Extracts strictly the allowlisted <c>build/{rid}/*</c> native binaries from a <c>.nupkg</c> archive
    /// into a sibling staging directory and swaps them into <paramref name="targetRuntimeDir"/> atomically.
    /// Rejects Zip-Slip entries, duplicates, reparse points, and oversized or truncated files.
    /// </summary>
    internal static void ExtractVulkanRuntimeFromNupkg(string nupkgPath, string targetRuntimeDir, string rid)
    {
        string[] expected = GetExpectedVulkanFiles(rid);
        if (expected.Length == 0)
            throw new NotSupportedException($"Unsupported Vulkan runtime identifier: '{rid}'.");
        if (string.IsNullOrWhiteSpace(nupkgPath) || !File.Exists(nupkgPath))
            throw new FileNotFoundException("Vulkan runtime package not found.", nupkgPath);
        if (JournalEventHelpers.HasReparsePointInPath(nupkgPath))
            throw new IOException("Vulkan package path cannot be a symbolic link or reparse point.");

        string fullTarget = Path.GetFullPath(targetRuntimeDir);
        string? parentDir = Path.GetDirectoryName(fullTarget);
        if (string.IsNullOrEmpty(parentDir))
            throw new IOException("Invalid Vulkan target runtime directory.");
        if (JournalEventHelpers.HasReparsePointInPath(fullTarget))
            throw new IOException("Vulkan target directory cannot traverse a symbolic link or reparse point.");

        var allowedMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (string file in expected)
            allowedMap[$"build/{rid}/{file}"] = file;

        Directory.CreateDirectory(parentDir);
        string stagingDir = $"{fullTarget}.staging.{Guid.NewGuid():N}";
        string backupDir = $"{fullTarget}.bak.{Guid.NewGuid():N}";
        Directory.CreateDirectory(stagingDir);

        try
        {
            var extracted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;

            using (var archive = ZipFile.OpenRead(nupkgPath))
            {
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name))
                        continue;

                    string normEntry = entry.FullName.Replace('\\', '/');
                    if (normEntry.StartsWith('/') || normEntry.Contains("..", StringComparison.Ordinal))
                        continue;

                    if (!allowedMap.TryGetValue(normEntry, out string? safeFileName))
                        continue;

                    if (!extracted.Add(safeFileName))
                        throw new InvalidDataException($"Duplicate Vulkan runtime entry '{safeFileName}'.");

                    if (entry.Length > MaxVulkanFileBytes)
                        throw new InvalidDataException($"Vulkan runtime entry '{safeFileName}' exceeds size limit.");

                    string destPath = Path.Combine(stagingDir, safeFileName);
                    long entryWritten = 0;
                    using var src = entry.Open();
                    using (var dst = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920))
                    {
                        byte[] buf = ArrayPool<byte>.Shared.Rent(65536);
                        try
                        {
                            int read;
                            while ((read = src.Read(buf, 0, buf.Length)) > 0)
                            {
                                entryWritten += read;
                                totalBytes += read;
                                if (entryWritten > MaxVulkanFileBytes || totalBytes > MaxVulkanTotalExtractedBytes)
                                    throw new InvalidDataException("Vulkan runtime archive exceeds maximum allowed extracted size.");
                                dst.Write(buf, 0, read);
                            }
                        }
                        finally
                        {
                            ArrayPool<byte>.Shared.Return(buf);
                        }
                        dst.Flush(flushToDisk: true);
                    }

                    if (entryWritten < MinVulkanBinaryBytes)
                        throw new InvalidDataException($"Vulkan runtime entry '{safeFileName}' is truncated ({entryWritten} bytes).");

                    if (!OperatingSystem.IsWindows())
                    {
                        try
                        {
                            File.SetUnixFileMode(
                                destPath,
                                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
                        }
                        catch
                        {
                            // Best-effort on filesystems without POSIX modes
                        }
                    }
                }
            }

            if (extracted.Count != expected.Length)
            {
                string missing = string.Join(", ", expected.Where(f => !extracted.Contains(f)));
                throw new InvalidDataException($"Vulkan runtime package is missing required files for '{rid}': {missing}.");
            }

            bool hadExisting = Directory.Exists(fullTarget);
            if (hadExisting)
                Directory.Move(fullTarget, backupDir);
            try
            {
                Directory.Move(stagingDir, fullTarget);
            }
            catch
            {
                if (hadExisting && Directory.Exists(backupDir) && !Directory.Exists(fullTarget))
                    try { Directory.Move(backupDir, fullTarget); } catch { }
                throw;
            }
            if (hadExisting && Directory.Exists(backupDir))
                try { Directory.Delete(backupDir, recursive: true); } catch { }
        }
        finally
        {
            if (Directory.Exists(stagingDir))
                try { Directory.Delete(stagingDir, recursive: true); } catch { }
        }
    }

    private void PruneOldVulkanRuntimeVersions(string activeVersion)
    {
        try
        {
            string vulkanRoot = Path.Combine(_rootDir, "vulkan");
            if (!Directory.Exists(vulkanRoot) || JournalEventHelpers.HasReparsePointInPath(vulkanRoot))
                return;
            foreach (string dir in Directory.EnumerateDirectories(vulkanRoot))
            {
                if (JournalEventHelpers.HasReparsePointInPath(dir))
                    continue;
                string name = Path.GetFileName(dir);
                if (!string.Equals(name, activeVersion, StringComparison.OrdinalIgnoreCase))
                    try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
        catch
        {
            // Best-effort cleanup of previous Whisper.net versions
        }
    }

    /// <summary>
    /// Transcribes a PCM16 WAV buffer completely offline using the in-process <c>Whisper.net</c> runtime.
    /// Offloads all I/O, resampling, model loading, and native inference onto the thread pool so UI callers
    /// never block, enforces a 45-second inference timeout, and awaits <see cref="WhisperProcessor.DisposeAsync"/>
    /// before releasing the factory lock. Automatically falls back to CPU if Vulkan GPU acceleration is unavailable
    /// or fails during initialization.
    /// </summary>
    public async Task<(bool Success, string Transcript)> TranscribeWavAsync(
        byte[] wavBytes,
        string? uiLanguage,
        string modelId,
        string? promptHint = null,
        bool useGpuVulkan = false,
        CancellationToken ct = default)
    {
        if (IsDisposed)
            return (false, "Whisper service is disposed.");
        if (wavBytes is null || wavBytes.Length <= 44)
            return (true, "");

        string normalizedModelId = ResolveModel(modelId).Id;
        string modelPath = GetModelPath(normalizedModelId);
        string lang = NormalizeWhisperLanguage(uiLanguage);
        string hint = BuildLocalizedPromptHint(uiLanguage, promptHint);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        linkedCts.CancelAfter(TimeSpan.FromSeconds(45));
        var sttCt = linkedCts.Token;

        return await Task.Run(async () =>
        {
            if (IsDisposed)
                return (false, "Whisper service is disposed.");
            if (!IsModelInstalled(normalizedModelId))
                return (false, Loc("whisperNotInstalledMsg"));

            if (!TryExtractPcm16MonoFloats(wavBytes, out float[] samples16k))
                return (false, Loc("whisperInvalidWavMsg"));
            if (samples16k.Length == 0)
                return (true, "");

            bool lockAcquired = false;
            try
            {
                await _inferenceLock.WaitAsync(sttCt).ConfigureAwait(false);
                lockAcquired = true;
            }
            catch (OperationCanceledException) when (IsDisposed && !ct.IsCancellationRequested)
            {
                return (false, "Whisper service is disposed.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return (false, Loc("whisperTimedOutMsg"));
            }

            try
            {
                if (IsDisposed)
                    return (false, "Whisper service is disposed.");

                bool vulkanDisabled = Volatile.Read(ref _vulkanSessionDisabled) != 0;
                bool wantVulkan = useGpuVulkan &&
                                  IsVulkanRuntimeInstalled() &&
                                  IsVulkanLoaderAvailable() &&
                                  !vulkanDisabled &&
                                  (RuntimeOptions.LoadedLibrary is null || RuntimeOptions.LoadedLibrary == RuntimeLibrary.Vulkan);

                if (_cachedFactory is null ||
                    !string.Equals(_loadedModelId, normalizedModelId, StringComparison.OrdinalIgnoreCase) ||
                    _loadedUseGpu != wantVulkan)
                {
                    DisposeCachedFactoryLocked();
                    bool createdWithGpu = false;
                    lock (NativeLoaderLock)
                    {
                        var sel = ResolveRuntimeSelection(
                            useGpuVulkan,
                            IsVulkanRuntimeInstalled(),
                            IsVulkanLoaderAvailable(),
                            Volatile.Read(ref _vulkanSessionDisabled) != 0,
                            RuntimeOptions.LoadedLibrary,
                            GetVulkanLibraryProbePath());

                        if (RuntimeOptions.LoadedLibrary is null)
                        {
                            RuntimeOptions.LibraryPath = sel.LibraryPath;
                            RuntimeOptions.RuntimeLibraryOrder = sel.Order;
                        }

                        if (sel.TryVulkan)
                        {
                            try
                            {
                                _cachedFactory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = true });
                                if (RuntimeOptions.LoadedLibrary == RuntimeLibrary.Vulkan)
                                {
                                    createdWithGpu = true;
                                }
                                else
                                {
                                    Volatile.Write(ref _vulkanSessionDisabled, 1);
                                    createdWithGpu = false;
                                }
                            }
                            catch (Exception gpuEx)
                            {
                                AppDiagnosticsLogger.Warn("WhisperSttService", $"Vulkan GPU init failed, falling back to CPU: {gpuEx.Message}");
                                Volatile.Write(ref _vulkanSessionDisabled, 1);
                                DisposeCachedFactoryLocked();
                                if (RuntimeOptions.LoadedLibrary is null)
                                {
                                    RuntimeOptions.LibraryPath = null;
                                    RuntimeOptions.RuntimeLibraryOrder = [RuntimeLibrary.Cpu, RuntimeLibrary.CpuNoAvx];
                                }
                                _cachedFactory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = false });
                                createdWithGpu = false;
                            }
                        }
                        else
                        {
                            _cachedFactory = WhisperFactory.FromPath(modelPath, new WhisperFactoryOptions { UseGpu = false });
                            createdWithGpu = false;
                        }
                    }
                    _loadedModelId = normalizedModelId;
                    _loadedUseGpu = createdWithGpu;
                }

                var factory = _cachedFactory;
                int threads = Math.Clamp(Environment.ProcessorCount / 2, 1, 8);
                var processor = factory.CreateBuilder()
                    .WithLanguage(lang)
                    .WithPrompt(hint)
                    .WithThreads(threads)
                    .Build();

                try
                {
                    var sb = new StringBuilder();
                    await foreach (var segment in processor.ProcessAsync(samples16k.AsMemory(), sttCt).ConfigureAwait(false))
                    {
                        if (!string.IsNullOrWhiteSpace(segment.Text))
                        {
                            if (sb.Length > 0)
                                sb.Append(' ');
                            sb.Append(segment.Text.Trim());
                        }
                    }

                    return (true, SanitizeTranscript(sb.ToString()));
                }
                finally
                {
                    // Must await DisposeAsync so the native whisper_full worker exits before the factory can be freed.
                    await processor.DisposeAsync().ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException) when (IsDisposed)
            {
                return (false, "Whisper service is disposed.");
            }
            catch (OperationCanceledException)
            {
                return (false, Loc("whisperTimedOutMsg"));
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("WhisperSttService", $"Whisper.net transcription failed: {ex.Message}");
                if (_loadedUseGpu)
                    Volatile.Write(ref _vulkanSessionDisabled, 1);
                InvalidateModelInstalledCache();
                DisposeCachedFactoryLocked();
                return (false, ex.Message);
            }
            finally
            {
                if (lockAcquired)
                {
                    if (IsDisposed || Volatile.Read(ref _evictRequested) != 0)
                        DisposeCachedFactoryLocked();
                    try { _inferenceLock.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Parses a standard PCM16 RIFF/WAVE payload (skipping metadata sub-chunks such as <c>LIST</c>,
    /// <c>JUNK</c>, or <c>fact</c>), downmixes multi-channel audio to mono, and linearly resamples
    /// to 16 kHz normalized floats bounded at 60 seconds.
    /// </summary>
    internal static bool TryExtractPcm16MonoFloats(ReadOnlySpan<byte> wavBytes, out float[] samples16k)
    {
        samples16k = Array.Empty<float>();
        if (wavBytes.Length < 44)
            return false;
        if (!wavBytes[..4].SequenceEqual("RIFF"u8) || !wavBytes.Slice(8, 4).SequenceEqual("WAVE"u8))
            return false;

        int audioFormat = 0;
        int channels = 0;
        int sampleRate = 0;
        int bitsPerSample = 0;
        int dataOffset = -1;
        int dataLength = 0;

        int pos = 12;
        while (pos + 8 <= wavBytes.Length)
        {
            ReadOnlySpan<byte> chunkId = wavBytes.Slice(pos, 4);
            uint rawChunkSize = BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.Slice(pos + 4, 4));
            pos += 8;

            long available = wavBytes.Length - pos;
            if (rawChunkSize > (uint)available)
            {
                // Tolerate streaming encoders that write placeholder size 0xFFFFFFFF in the final data chunk.
                if (chunkId.SequenceEqual("data"u8) && available >= 0)
                    rawChunkSize = (uint)available;
                else
                    return false;
            }

            int chunkSize = (int)rawChunkSize;
            if (chunkId.SequenceEqual("fmt "u8))
            {
                if (chunkSize < 16)
                    return false;
                audioFormat = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.Slice(pos, 2));
                channels = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.Slice(pos + 2, 2));
                sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(wavBytes.Slice(pos + 4, 4));
                bitsPerSample = BinaryPrimitives.ReadUInt16LittleEndian(wavBytes.Slice(pos + 14, 2));
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                dataOffset = pos;
                dataLength = chunkSize;
                break;
            }

            pos += chunkSize + (chunkSize & 1);
        }

        if (audioFormat != 1 || bitsPerSample != 16 || channels is < 1 or > 8 ||
            sampleRate is < 8000 or > 192000 || dataOffset < 0)
        {
            return false;
        }

        int bytesPerFrame = channels * 2;
        int totalFrames = dataLength / bytesPerFrame;
        if (totalFrames <= 0)
        {
            samples16k = Array.Empty<float>();
            return true;
        }

        // Cap source frames so even high-rate uploads never allocate more than 60 s of 16 kHz audio.
        long maxSourceFrames = (long)sampleRate * 60;
        if (totalFrames > maxSourceFrames)
            totalFrames = (int)maxSourceFrames;

        ReadOnlySpan<byte> pcmSpan = wavBytes.Slice(dataOffset, totalFrames * bytesPerFrame);
        static float ReadMonoSample(ReadOnlySpan<byte> pcm, int frameIndex, int channels, int bytesPerFrame)
        {
            int frameBase = frameIndex * bytesPerFrame;
            if (channels == 1)
                return BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(frameBase, 2)) / 32768f;
            float sum = 0f;
            for (int ch = 0; ch < channels; ch++)
                sum += BinaryPrimitives.ReadInt16LittleEndian(pcm.Slice(frameBase + (ch * 2), 2)) / 32768f;
            return sum / channels;
        }

        if (sampleRate == TargetSampleRate)
        {
            float[] mono = new float[totalFrames];
            for (int i = 0; i < totalFrames; i++)
                mono[i] = ReadMonoSample(pcmSpan, i, channels, bytesPerFrame);
            samples16k = mono;
            return true;
        }

        double ratio = (double)sampleRate / TargetSampleRate;
        int outLen = Math.Min(MaxAudioSamples16k, Math.Max(1, (int)(totalFrames / ratio)));
        float[] resampled = new float[outLen];
        for (int i = 0; i < outLen; i++)
        {
            double srcPos = i * ratio;
            int idx = (int)srcPos;
            double frac = srcPos - idx;
            int idx0 = Math.Min(idx, totalFrames - 1);
            int idx1 = Math.Min(idx + 1, totalFrames - 1);
            float s0 = ReadMonoSample(pcmSpan, idx0, channels, bytesPerFrame);
            float s1 = idx1 == idx0 ? s0 : ReadMonoSample(pcmSpan, idx1, channels, bytesPerFrame);
            resampled[i] = (float)(s0 + ((s1 - s0) * frac));
        }

        samples16k = resampled;
        return true;
    }

    /// <summary>
    /// Builds a localized Elite Dangerous vocabulary prompt hint for Whisper across all 6 HUDnopy languages.
    /// </summary>
    public static string BuildLocalizedPromptHint(string? uiLanguage, string? wakeWord)
    {
        string w = string.IsNullOrWhiteSpace(wakeWord) ? "COVAS" : wakeWord.Trim();
        return NormalizeWhisperLanguage(uiLanguage) switch
        {
            "es" => $"{w}, Elite Dangerous, BGS, tick, FSD, Supercrucero, combustible, escudos, plataforma, salto, exobiología, Fleet Carrier",
            "fr" => $"{w}, Elite Dangerous, BGS, tick, FSD, Supernavigation, carburant, boucliers, aire d'atterrissage, saut, exobiologie, Fleet Carrier",
            "de" => $"{w}, Elite Dangerous, BGS, Tick, FSA, Supercruise, Treibstoff, Schilde, Landeplatz, Sprung, Exobiologie, Fleet Carrier",
            "ru" => $"{w}, Elite Dangerous, BGS, тик, FSD, суперкруиз, топливо, щиты, посадочная площадка, прыжок, экзобиология, авионосец",
            "pt" => $"{w}, Elite Dangerous, BGS, tick, FSD, Supercruzeiro, combustível, escudos, plataforma, salto, exobiologia, Fleet Carrier",
            _ => $"{w}, Elite Dangerous, BGS, tick, FSD, Supercruise, fuel, shields, landing pad, jump, exobiology, Fleet Carrier"
        };
    }

    internal static string NormalizeWhisperLanguage(string? uiLanguage)
    {
        if (string.IsNullOrWhiteSpace(uiLanguage) || uiLanguage.Length < 2)
            return "auto";
        string iso = uiLanguage[..2].ToLowerInvariant();
        return iso is "es" or "en" or "fr" or "de" or "ru" or "pt" ? iso : "auto";
    }

    internal static string SanitizeTranscript(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";
        string stripped = BracketNoiseRegex().Replace(raw, " ");
        return string.Join(' ', stripped.Split(TranscriptWhitespaceChars, StringSplitOptions.RemoveEmptyEntries));
    }

    internal static bool IsAllowedModelDownloadUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo))
            return false;
        if (IPAddress.TryParse(uri.Host, out _))
            return false;

        string host = uri.Host;
        return host.Equals("huggingface.co", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".huggingface.co", StringComparison.OrdinalIgnoreCase) ||
               host.EndsWith(".hf.co", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsAllowedVulkanDownloadUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo))
            return false;
        if (IPAddress.TryParse(uri.Host, out _))
            return false;

        return uri.Host.Equals("api.nuget.org", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<HttpResponseMessage> GetWithValidatedRedirectsAsync(string url, Func<Uri, bool> hostValidator, CancellationToken ct)
    {
        string currentUrl = url;
        for (int redirectCount = 0; redirectCount < 6; redirectCount++)
        {
            if (!Uri.TryCreate(currentUrl, UriKind.Absolute, out var uri) || !hostValidator(uri))
                throw new HttpRequestException($"Blocked untrusted Whisper download URL: '{currentUrl}'.");

            var resp = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int status = (int)resp.StatusCode;
            if (status is >= 300 and < 400 && resp.Headers.Location is { } location)
            {
                var nextUri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                resp.Dispose();
                if (!hostValidator(nextUri))
                    throw new HttpRequestException($"Blocked untrusted Whisper redirect target: '{nextUri}'.");
                currentUrl = nextUri.AbsoluteUri;
                continue;
            }
            return resp;
        }
        throw new HttpRequestException("Too many redirects while downloading Whisper resource.");
    }

    private async Task DownloadFileAsync(string url, string destinationPath, long minBytes, long maxBytes, Func<Uri, bool> hostValidator, IProgress<string>? progress, string label, CancellationToken ct)
    {
        using var resp = await GetWithValidatedRedirectsAsync(url, hostValidator, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        long? total = resp.Content.Headers.ContentLength;
        if (total > maxBytes)
            throw new IOException($"Remote file '{label}' exceeds maximum allowed size.");

        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var dst = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);

            long downloaded = 0;
            int lastBucket = -1;
            while (true)
            {
                readCts.CancelAfter(TimeSpan.FromSeconds(30));
                int read = await src.ReadAsync(buffer, readCts.Token).ConfigureAwait(false);
                readCts.CancelAfter(Timeout.InfiniteTimeSpan);
                if (read <= 0)
                    break;

                downloaded += read;
                if (downloaded > maxBytes)
                    throw new IOException($"Downloaded file '{label}' exceeds maximum allowed size.");

                await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                if (total is > 0)
                {
                    int pct = Math.Clamp((int)(downloaded * 100 / total.Value), 0, 100);
                    int bucket = pct / 10;
                    if (bucket != lastBucket)
                    {
                        lastBucket = bucket;
                        progress?.Report($"Downloading {label}: {bucket * 10}%");
                    }
                }
            }

            await dst.FlushAsync(ct).ConfigureAwait(false);
            dst.Flush(flushToDisk: true);
            if (downloaded < minBytes || downloaded > maxBytes || (total is > 0 && downloaded != total.Value))
                throw new IOException($"Downloaded file '{label}' is incomplete ({downloaded} of {total?.ToString() ?? "unknown"} bytes).");
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        bool locked = false;
        try { locked = _inferenceLock.Wait(TimeSpan.FromSeconds(3)); } catch (ObjectDisposedException) { }
        if (locked)
        {
            try
            {
                DisposeCachedFactoryLocked();
            }
            finally
            {
                try { _inferenceLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
        else
        {
            // Never dispose native WhisperFactory concurrently with an active inference;
            // TranscribeWavAsync's finally block will release it once IsDisposed is observed.
            Volatile.Write(ref _evictRequested, 1);
        }
        _http.Dispose();
    }
}
