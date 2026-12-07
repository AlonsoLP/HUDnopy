// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/WhisperSttService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Portable on-demand Whisper.cpp offline speech-to-text engine manager
//              supporting a resident in-memory whisper-server.exe daemon (low-latency
//              loopback HTTP inference) with whisper-cli.exe fallback.
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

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
/// Manages portable offline Whisper.cpp binaries and GGML models under %LocalAppData%\HUDnopy\whisper\.
/// Uses a resident localhost whisper-server.exe process (lazy-started on first transcription) to keep
/// the GGML model warm in RAM (~120-250 ms inference, zero per-utterance disk I/O), with automatic
/// fallback to whisper-cli.exe if whisper-server.exe is unavailable.
/// </summary>
public sealed partial class WhisperSttService : IDisposable
{
    private const string WhisperReleasesApiUrl =
        "https://api.github.com/repos/ggml-org/whisper.cpp/releases?per_page=10";
    private static readonly string[] FallbackWhisperZipUrls =
    [
        "https://github.com/ggml-org/whisper.cpp/releases/download/v1.7.6/whisper-bin-x64.zip",
        "https://github.com/ggml-org/whisper.cpp/releases/download/v1.7.4/whisper-bin-x64.zip"
    ];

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
            142)
    };

    private const int MaxZipEntries = 256;
    private const long MaxZipUncompressedBytes = 250L * 1024 * 1024;
    private const long MaxZipDownloadBytes = 200L * 1024 * 1024;
    private const long MaxModelDownloadBytes = 600L * 1024 * 1024;

    private static readonly string[] CliExeNames = ["whisper-cli.exe", "main.exe"];
    private static readonly string[] ServerExeNames = ["whisper-server.exe", "server.exe"];
    private static readonly char[] TranscriptWhitespaceChars = ['\r', '\n', '\t', ' '];

    private readonly string _rootDir;
    private readonly HttpClient _http;
    private readonly HttpClient _localHttp;
    private readonly SemaphoreSlim _serverLock = new(1, 1);
    private readonly SemaphoreSlim _inferenceLock = new(1, 1);
    private readonly Lock _serverProcLock = new();
    private readonly CancellationTokenSource _disposeCts = new();
    private int _serverGeneration;
    private Process? _serverProcess;
    private int _serverPort;
    private string _loadedModelId = "";
    private volatile string? _cachedExePath;
    private volatile string? _cachedServerExePath;
    private long _lastMissingCliTick;
    private long _lastMissingServerTick;
    private volatile bool _disposed;

    [GeneratedRegex(@"\[[^\]]*\]|\([^\)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex BracketNoiseRegex();

    public WhisperSttService(string? customRootDir = null)
    {
        _rootDir = string.IsNullOrWhiteSpace(customRootDir)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "HUDnopy", "whisper")
            : customRootDir;
        _http = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromMinutes(5), allowAutoRedirect: false);
        _localHttp = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }, disposeHandler: true)
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
    }

    private static bool IsValidWhisperBinary(string exePath)
    {
        if (!File.Exists(exePath))
            return false;
        string? dir = Path.GetDirectoryName(exePath);
        if (string.IsNullOrEmpty(dir))
            return false;
        string fileName = Path.GetFileName(exePath);
        if (fileName.Equals("main.exe", StringComparison.OrdinalIgnoreCase) ||
            fileName.Equals("server.exe", StringComparison.OrdinalIgnoreCase))
            return true;
        return File.Exists(Path.Combine(dir, "whisper.dll")) ||
               File.Exists(Path.Combine(dir, "ggml.dll")) ||
               File.Exists(Path.Combine(dir, "ggml-base.dll"));
    }

    public string? FindExecutablePath()
    {
        if (!string.IsNullOrEmpty(_cachedExePath) && IsValidWhisperBinary(_cachedExePath))
            return _cachedExePath;

        long missingTick = Volatile.Read(ref _lastMissingCliTick);
        if (missingTick != 0 && Environment.TickCount64 - missingTick < 5000)
            return null;

        if (!Directory.Exists(_rootDir))
        {
            Volatile.Write(ref _lastMissingCliTick, Environment.TickCount64);
            return null;
        }
        foreach (string exeName in CliExeNames)
        {
            try
            {
                string? match = Directory.EnumerateFiles(_rootDir, exeName, SearchOption.AllDirectories)
                    .FirstOrDefault(IsValidWhisperBinary);
                if (match is not null)
                {
                    Volatile.Write(ref _lastMissingCliTick, 0);
                    return _cachedExePath = match;
                }
            }
            catch
            {
            }
        }
        Volatile.Write(ref _lastMissingCliTick, Environment.TickCount64);
        return null;
    }

    public string? FindServerExecutablePath()
    {
        if (!string.IsNullOrEmpty(_cachedServerExePath) && IsValidWhisperBinary(_cachedServerExePath))
            return _cachedServerExePath;

        long missingTick = Volatile.Read(ref _lastMissingServerTick);
        if (missingTick != 0 && Environment.TickCount64 - missingTick < 5000)
            return null;

        if (!Directory.Exists(_rootDir))
        {
            Volatile.Write(ref _lastMissingServerTick, Environment.TickCount64);
            return null;
        }
        foreach (string exeName in ServerExeNames)
        {
            try
            {
                string? match = Directory.EnumerateFiles(_rootDir, exeName, SearchOption.AllDirectories)
                    .FirstOrDefault(IsValidWhisperBinary);
                if (match is not null)
                {
                    Volatile.Write(ref _lastMissingServerTick, 0);
                    return _cachedServerExePath = match;
                }
            }
            catch
            {
            }
        }
        Volatile.Write(ref _lastMissingServerTick, Environment.TickCount64);
        return null;
    }

    public string GetModelPath(string modelId)
    {
        var info = ResolveModel(modelId);
        return Path.Combine(_rootDir, "models", info.FileName);
    }

    public bool IsEngineInstalled() => FindServerExecutablePath() is not null || FindExecutablePath() is not null;

    public bool IsModelInstalled(string modelId)
    {
        string path = GetModelPath(modelId);
        return IsValidGgmlModelFile(path, minBytes: 1_000_000);
    }

    private static bool IsValidGgmlModelFile(string path, long minBytes)
    {
        try
        {
            if (!File.Exists(path))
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

    private readonly SemaphoreSlim _installLock = new(1, 1);

    /// <summary>
    /// Stops any running resident whisper-server.exe process and releases its RAM.
    /// </summary>
    public void StopResidentServer() => StopResidentServerCore(expectedGen: null);

    private void StopResidentServerIfGeneration(int expectedGen) => StopResidentServerCore(expectedGen);

    private void StopResidentServerCore(int? expectedGen)
    {
        Process? dead;
        lock (_serverProcLock)
        {
            if (expectedGen.HasValue && _serverGeneration != expectedGen.Value)
                return;
            _serverGeneration++;
            dead = _serverProcess;
            _serverProcess = null;
            _serverPort = 0;
            _loadedModelId = "";
        }
        if (dead is not null)
        {
            try
            {
                if (!dead.HasExited)
                {
                    dead.Kill(entireProcessTree: true);
                    dead.WaitForExit(400);
                }
            }
            catch { }
            try { dead.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Downloads and extracts the portable whisper.cpp Windows x64 binaries and the requested GGML model on demand.
    /// </summary>
    public async Task<(bool Success, string Message)> EnsureInstalledAsync(
        string modelId,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (_disposed)
            return (false, "Whisper service is disposed.");

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        var opCt = linkedCts.Token;

        bool lockAcquired = false;
        try
        {
            await _installLock.WaitAsync(opCt).ConfigureAwait(false);
            lockAcquired = true;

            Directory.CreateDirectory(_rootDir);
            Directory.CreateDirectory(Path.Combine(_rootDir, "models"));

            if (!IsEngineInstalled())
            {
                progress?.Report("Resolving latest Whisper.cpp Windows x64 release...");
                IReadOnlyList<(string Url, string? Sha256)> candidates = await ResolveWhisperZipUrlsAsync(opCt).ConfigureAwait(false);
                progress?.Report("Downloading Whisper.cpp portable engine...");
                string zipPath = Path.Combine(_rootDir, "whisper-bin-x64.zip");
                string zipPartPath = zipPath + ".part";
                string stagingDir = Path.Combine(_rootDir, $".staging_{Guid.NewGuid():N}");
                try
                {
                    Exception? lastDownloadEx = null;
                    bool downloaded = false;
                    foreach (var (zipUrl, expectedSha256) in candidates)
                    {
                        opCt.ThrowIfCancellationRequested();
                        try
                        {
                            await DownloadFileAsync(zipUrl, zipPartPath, minBytes: 500_000, MaxZipDownloadBytes, progress, "Engine", opCt).ConfigureAwait(false);
                            if (!string.IsNullOrEmpty(expectedSha256) && !VerifyFileSha256(zipPartPath, expectedSha256))
                                throw new InvalidDataException($"SHA-256 digest mismatch for '{zipUrl}'.");
                            File.Move(zipPartPath, zipPath, overwrite: true);
                            downloaded = true;
                            break;
                        }
                        catch (OperationCanceledException) when (opCt.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception dlEx)
                        {
                            lastDownloadEx = dlEx;
                            AppDiagnosticsLogger.Warn("WhisperSttService", $"Engine download failed from '{zipUrl}': {dlEx.Message}");
                            try { if (File.Exists(zipPartPath)) File.Delete(zipPartPath); } catch { }
                        }
                    }

                    if (!downloaded)
                        throw lastDownloadEx ?? new HttpRequestException("Unable to download Whisper.cpp binaries.");

                    StopResidentServer();
                    progress?.Report("Extracting Whisper.cpp...");
                    await Task.Run(() =>
                    {
                        Directory.CreateDirectory(stagingDir);
                        ExtractZipSafely(zipPath, stagingDir, MaxZipEntries, MaxZipUncompressedBytes);
                        MergeDirectoryContents(stagingDir, _rootDir);
                    }, opCt).ConfigureAwait(false);

                    _cachedExePath = null;
                    _cachedServerExePath = null;
                    Volatile.Write(ref _lastMissingCliTick, 0);
                    Volatile.Write(ref _lastMissingServerTick, 0);
                }
                finally
                {
                    try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, recursive: true); } catch { }
                    try { if (File.Exists(zipPartPath)) File.Delete(zipPartPath); } catch { }
                    try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch { }
                }
            }

            var model = ResolveModel(modelId);
            string modelPath = GetModelPath(model.Id);
            if (!IsModelInstalled(model.Id))
            {
                progress?.Report($"Downloading {model.FileName} (~{model.ApproximateSizeMb} MB)...");
                string tmpPath = modelPath + ".part";
                try
                {
                    await DownloadFileAsync(model.DownloadUrl, tmpPath, minBytes: 1_000_000, MaxModelDownloadBytes, progress, model.FileName, opCt).ConfigureAwait(false);
                    if (!IsValidGgmlModelFile(tmpPath, minBytes: 1_000_000))
                        throw new InvalidDataException("Downloaded GGML model file failed header integrity verification.");
                    File.Move(tmpPath, modelPath, overwrite: true);
                }
                catch
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    throw;
                }
            }

            if (!IsEngineInstalled() || !IsModelInstalled(model.Id))
                return (false, "Whisper installation incomplete: executable or model not found.");

            return (true, $"Whisper offline ready ({model.Id}).");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (_disposed)
        {
            return (false, "Whisper service is disposed.");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("WhisperSttService", $"Install failed: {ex.Message}");
            return (false, $"Whisper install error: {ex.Message}");
        }
        finally
        {
            if (lockAcquired)
                try { _installLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private static void MergeDirectoryContents(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (string subDir in Directory.EnumerateDirectories(sourceDir))
        {
            string targetSubDir = Path.Combine(destDir, Path.GetFileName(subDir));
            MergeDirectoryContents(subDir, targetSubDir);
        }
        foreach (string file in Directory.EnumerateFiles(sourceDir))
        {
            string destFile = Path.Combine(destDir, Path.GetFileName(file));
            File.Move(file, destFile, overwrite: true);
        }
    }

    /// <summary>
    /// Transcribes a 16 kHz PCM WAV buffer completely offline. Prefers the resident in-memory
    /// whisper-server.exe daemon for low latency and falls back to whisper-cli.exe if needed.
    /// </summary>
    public async Task<(bool Success, string Transcript)> TranscribeWavAsync(
        byte[] wavBytes,
        string? uiLanguage,
        string modelId,
        string? promptHint = null,
        CancellationToken ct = default)
    {
        if (_disposed)
            return (false, "Whisper service is disposed.");
        if (wavBytes is null || wavBytes.Length <= 44)
            return (true, "");

        if (!IsModelInstalled(modelId))
            return (false, "Whisper offline is not installed yet. Click 'Install Whisper' in Settings -> COVAS AI.");
        string modelPath = GetModelPath(modelId);

        string lang = NormalizeWhisperLanguage(uiLanguage);
        string hint = string.IsNullOrWhiteSpace(promptHint)
            ? "COVAS, Elite Dangerous, BGS, tick, FSD, Supercruise"
            : $"{promptHint.Trim()}, Elite Dangerous, BGS, tick, FSD, Supercruise";

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        var sttCt = linkedCts.Token;

        try
        {
            await _inferenceLock.WaitAsync(sttCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposed && !ct.IsCancellationRequested)
        {
            return (false, "Whisper service is disposed.");
        }

        try
        {
            if (_disposed)
                return (false, "Whisper service is disposed.");

            // 1. Fast path: resident in-memory whisper-server.exe (zero model reload, zero temp WAV files)
            if (FindServerExecutablePath() is not null)
            {
                var (ok, transcript, skipCliFallback) = await TryTranscribeViaResidentServerAsync(wavBytes, lang, modelId, modelPath, hint, sttCt).ConfigureAwait(false);
                if (ok)
                    return (true, transcript);
                if (skipCliFallback)
                    return (false, transcript);
            }

            if (_disposed)
                return (false, "Whisper service is disposed.");

            // 2. Fallback path: one-shot whisper-cli.exe
            return await TranscribeViaCliAsync(wavBytes, lang, modelPath, hint, sttCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_disposed && !ct.IsCancellationRequested)
        {
            return (false, "Whisper service is disposed.");
        }
        finally
        {
            try { _inferenceLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task<(bool Success, string Transcript, bool SkipCliFallback)> TryTranscribeViaResidentServerAsync(
        byte[] wavBytes,
        string lang,
        string modelId,
        string modelPath,
        string promptHint,
        CancellationToken ct)
    {
        int serverGen = 0;
        try
        {
            (int port, serverGen) = await EnsureResidentServerStartedAsync(modelId, modelPath, ct).ConfigureAwait(false);
            if (port <= 0)
                return (false, "", false);

            using var content = new MultipartFormDataContent();
            var wavContent = new ByteArrayContent(wavBytes);
            wavContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            content.Add(wavContent, "file", "audio.wav");
            content.Add(new StringContent("json"), "response_format");
            content.Add(new StringContent(lang), "language");
            if (!string.IsNullOrWhiteSpace(promptHint))
                content.Add(new StringContent(promptHint), "prompt");

            using var resp = await _localHttp.PostAsync($"http://127.0.0.1:{port}/inference", content, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                int code = (int)resp.StatusCode;
                if (code is < 400 or >= 500)
                    StopResidentServerIfGeneration(serverGen);
                return (false, "", false);
            }

            string body = await HttpClientHeaderDefaults.ReadBoundedStringAsync(resp.Content, 1024 * 1024, ct).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.TryGetProperty("error", out _) ||
                !root.TryGetProperty("text", out var tp) ||
                tp.ValueKind != JsonValueKind.String)
            {
                StopResidentServerIfGeneration(serverGen);
                return (false, "", false);
            }

            string clean = SanitizeTranscript(tp.GetString() ?? "");
            // An empty/blank-audio transcript is a valid inference result (silence/noise), not a server failure.
            return (true, clean, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            AppDiagnosticsLogger.Warn("WhisperSttService", "Resident whisper-server inference timed out.");
            if (serverGen > 0)
                StopResidentServerIfGeneration(serverGen);
            return (false, "Whisper transcription timed out.", true);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("WhisperSttService", $"Resident whisper-server failed, falling back to CLI: {ex.Message}");
            if (serverGen > 0)
                StopResidentServerIfGeneration(serverGen);
            return (false, "", false);
        }
    }

    private async Task<(int Port, int Generation)> EnsureResidentServerStartedAsync(string modelId, string modelPath, CancellationToken ct)
    {
        await _serverLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_serverProcLock)
            {
                if (_serverProcess is { HasExited: false } &&
                    _serverPort > 0 &&
                    string.Equals(_loadedModelId, modelId, StringComparison.OrdinalIgnoreCase))
                {
                    return (_serverPort, _serverGeneration);
                }
                if (_disposed)
                    return (0, _serverGeneration);
            }

            StopResidentServer();
            int myGen;
            lock (_serverProcLock)
            {
                if (_disposed)
                    return (0, _serverGeneration);
                myGen = _serverGeneration;
            }

            string? serverExe = FindServerExecutablePath();
            if (serverExe is null)
                return (0, myGen);

            for (int attempt = 0; attempt < 2; attempt++)
            {
                int port = AllocateLoopbackPort();
                var psi = new ProcessStartInfo
                {
                    FileName = serverExe,
                    WorkingDirectory = Path.GetDirectoryName(serverExe) ?? _rootDir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("--host");
                psi.ArgumentList.Add("127.0.0.1");
                psi.ArgumentList.Add("--port");
                psi.ArgumentList.Add(port.ToString(System.Globalization.CultureInfo.InvariantCulture));
                psi.ArgumentList.Add("-l");
                psi.ArgumentList.Add("auto");
                psi.ArgumentList.Add("-m");
                psi.ArgumentList.Add(modelPath);

                var proc = Process.Start(psi);
                if (proc is null)
                    return (0, myGen);

                bool promoted = false;
                bool earlyExit = false;
                try
                {
                    // Drain stdout/stderr asynchronously so buffers never deadlock
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    // Wait for the loopback HTTP listener to respond (up to 12s for cold model load / AV scan)
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 12000 && !proc.HasExited && !ct.IsCancellationRequested && !_disposed)
                    {
                        if (await IsServerHttpReadyAsync(port, ct).ConfigureAwait(false))
                        {
                            lock (_serverProcLock)
                            {
                                if (_disposed || _serverGeneration != myGen || proc.HasExited)
                                    return (0, myGen);
                                _serverProcess = proc;
                                _serverPort = port;
                                _loadedModelId = modelId;
                                promoted = true;
                            }
                            AppDiagnosticsLogger.Info("WhisperSttService", $"Resident whisper-server ready on 127.0.0.1:{port} ({modelId}).");
                            return (port, myGen);
                        }
                        await Task.Delay(100, ct).ConfigureAwait(false);
                    }

                    earlyExit = proc.HasExited;
                }
                finally
                {
                    if (!promoted)
                    {
                        try
                        {
                            if (!proc.HasExited)
                            {
                                proc.Kill(entireProcessTree: true);
                                proc.WaitForExit(300);
                            }
                        }
                        catch { }
                        try { proc.Dispose(); } catch { }
                    }
                }

                if (!earlyExit)
                    break;
            }

            return (0, myGen);
        }
        finally
        {
            try { _serverLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    private async Task<(bool Success, string Transcript)> TranscribeViaCliAsync(
        byte[] wavBytes,
        string lang,
        string modelPath,
        string promptHint,
        CancellationToken ct)
    {
        string? exe = FindExecutablePath();
        if (exe is null)
            return (false, "Whisper offline executable not found. Click 'Install Whisper' in Settings -> COVAS AI.");

        string tempWav = Path.Combine(Path.GetTempPath(), $"hudnopy_stt_{Guid.NewGuid():N}.wav");
        try
        {
            Process? proc = null;
            try
            {
                await File.WriteAllBytesAsync(tempWav, wavBytes, ct).ConfigureAwait(false);

                string safeHint = promptHint.Replace('\r', ' ').Replace('\n', ' ').Trim();
                var psi = new ProcessStartInfo
                {
                    FileName = exe,
                    WorkingDirectory = Path.GetDirectoryName(exe) ?? _rootDir,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                psi.ArgumentList.Add("-m");
                psi.ArgumentList.Add(modelPath);
                psi.ArgumentList.Add("-f");
                psi.ArgumentList.Add(tempWav);
                psi.ArgumentList.Add("-l");
                psi.ArgumentList.Add(lang);
                psi.ArgumentList.Add("-nt");
                psi.ArgumentList.Add("--no-prints");
                if (!string.IsNullOrWhiteSpace(safeHint))
                {
                    psi.ArgumentList.Add("--prompt");
                    psi.ArgumentList.Add(safeHint);
                }

                proc = Process.Start(psi);
                if (proc is null)
                    return (false, "Failed to start whisper-cli.exe.");

                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(25));

                Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync(timeoutCts.Token);
                Task<string> stderrTask = proc.StandardError.ReadToEndAsync(timeoutCts.Token);
                try
                {
                    await Task.WhenAll(proc.WaitForExitAsync(timeoutCts.Token), stdoutTask, stderrTask).ConfigureAwait(false);
                }
                catch
                {
                    _ = stdoutTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    _ = stderrTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    throw;
                }

                string stdout = await stdoutTask.ConfigureAwait(false);
                string stderr = await stderrTask.ConfigureAwait(false);
                if (proc.ExitCode != 0)
                {
                    string detail = string.IsNullOrWhiteSpace(stderr) ? $"exit code {proc.ExitCode}" : stderr.Trim();
                    AppDiagnosticsLogger.Warn("WhisperSttService", $"CLI transcription exited with code {proc.ExitCode}: {detail}");
                    return (false, $"Whisper CLI error ({proc.ExitCode}).");
                }

                string clean = SanitizeTranscript(stdout);
                return (true, clean);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
                throw;
            }
            catch (OperationCanceledException)
            {
                // Never leave an orphan whisper-cli.exe consuming CPU after a timeout or cancellation.
                try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
                return (false, "Whisper transcription timed out.");
            }
            catch (Exception ex)
            {
                try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
                AppDiagnosticsLogger.Warn("WhisperSttService", $"CLI transcription failed: {ex.Message}");
                return (false, $"Whisper error: {ex.Message}");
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
        finally
        {
            try { if (File.Exists(tempWav)) File.Delete(tempWav); } catch { }
        }
    }

    private static int AllocateLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private async Task<bool> IsServerHttpReadyAsync(int port, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(300);
            using var resp = await _localHttp.GetAsync($"http://127.0.0.1:{port}/", HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            return resp.IsSuccessStatusCode;
        }
        catch
        {
            return false;
        }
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

    private static bool IsValidGitHubReleaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
            return false;
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo))
            return false;
        return uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsAllowedDownloadUri(Uri uri)
    {
        if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo))
            return false;
        if (IPAddress.TryParse(uri.Host, out _))
            return false;

        string host = uri.Host;
        return host.Equals("github.com", StringComparison.OrdinalIgnoreCase) ||
               host.Equals("api.github.com", StringComparison.OrdinalIgnoreCase) ||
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
                throw new HttpRequestException($"Blocked untrusted Whisper download URL: '{currentUrl}'.");

            var resp = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            int status = (int)resp.StatusCode;
            if (status is >= 300 and < 400 && resp.Headers.Location is { } location)
            {
                var nextUri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                resp.Dispose();
                if (!IsAllowedDownloadUri(nextUri))
                    throw new HttpRequestException($"Blocked untrusted Whisper redirect target: '{nextUri}'.");
                currentUrl = nextUri.AbsoluteUri;
                continue;
            }
            return resp;
        }
        throw new HttpRequestException("Too many redirects while downloading Whisper resource.");
    }

    private static string? ParseSha256Digest(JsonElement asset)
    {
        if (!asset.TryGetProperty("digest", out var digestProp) || digestProp.ValueKind != JsonValueKind.String)
            return null;
        string? raw = digestProp.GetString();
        if (string.IsNullOrWhiteSpace(raw) || !raw.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            return null;
        string hex = raw["sha256:".Length..].Trim();
        return hex.Length == 64 ? hex : null;
    }

    private static bool VerifyFileSha256(string filePath, string expectedHex)
    {
        try
        {
            Span<byte> expectedBytes = stackalloc byte[32];
            if (Convert.FromHexString(expectedHex, expectedBytes, out _, out int written) != OperationStatus.Done || written != 32)
                return false;

            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            Span<byte> actualBytes = stackalloc byte[32];
            SHA256.HashData(fs, actualBytes);
            return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
        }
        catch
        {
            return false;
        }
    }

    private static void ExtractZipSafely(string zipPath, string destinationDir, int maxEntries, long maxTotalBytes)
    {
        string rootFull = Path.GetFullPath(destinationDir);
        if (!rootFull.EndsWith(Path.DirectorySeparatorChar))
            rootFull += Path.DirectorySeparatorChar;

        using var archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > maxEntries)
            throw new InvalidDataException($"Zip archive exceeds entry limit ({archive.Entries.Count} > {maxEntries}).");

        long totalBytes = 0;
        Span<byte> buf = stackalloc byte[8192];
        foreach (var entry in archive.Entries)
        {
            uint unixMode = (uint)(entry.ExternalAttributes >> 16) & 0xF000u;
            if (unixMode == 0xA000u)
                continue;

            string destPath = Path.GetFullPath(Path.Combine(rootFull, entry.FullName));
            if (!destPath.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Blocked unsafe zip entry path: '{entry.FullName}'.");

            if (string.IsNullOrEmpty(entry.Name) || entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(destPath);
                continue;
            }

            if (entry.Length > maxTotalBytes || totalBytes + entry.Length > maxTotalBytes)
                throw new InvalidDataException("Zip archive uncompressed size exceeds limit.");

            string? parentDir = Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(parentDir))
                Directory.CreateDirectory(parentDir);

            using var entryStream = entry.Open();
            using var outFs = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None);
            int read;
            while ((read = entryStream.Read(buf)) > 0)
            {
                totalBytes += read;
                if (totalBytes > maxTotalBytes)
                    throw new InvalidDataException("Zip archive extracted byte limit exceeded.");
                outFs.Write(buf[..read]);
            }
        }
    }

    private async Task<IReadOnlyList<(string Url, string? Sha256)>> ResolveWhisperZipUrlsAsync(CancellationToken ct)
    {
        var candidates = new List<(string Url, string? Sha256)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var resp = await GetWithValidatedRedirectsAsync(WhisperReleasesApiUrl, ct).ConfigureAwait(false);
            if (resp.IsSuccessStatusCode)
            {
                string json = await HttpClientHeaderDefaults.ReadBoundedStringAsync(resp.Content, 512 * 1024, ct).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var release in doc.RootElement.EnumerateArray())
                    {
                        bool isDraft = release.TryGetProperty("draft", out var dProp) && dProp.ValueKind == JsonValueKind.True;
                        bool isPre = release.TryGetProperty("prerelease", out var pProp) && pProp.ValueKind == JsonValueKind.True;
                        if (isDraft || isPre)
                            continue;
                        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                            continue;
                        foreach (var asset in assets.EnumerateArray())
                        {
                            string name = asset.TryGetProperty("name", out var np) ? (np.GetString() ?? "") : "";
                            string dl = asset.TryGetProperty("browser_download_url", out var dp) ? (dp.GetString() ?? "") : "";
                            if (name.Equals("whisper-bin-x64.zip", StringComparison.OrdinalIgnoreCase) &&
                                IsValidGitHubReleaseUrl(dl) &&
                                seen.Add(dl))
                            {
                                candidates.Add((dl, ParseSha256Digest(asset)));
                            }
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("WhisperSttService", $"GitHub release lookup failed, using fallback URLs: {ex.Message}");
        }

        foreach (string fb in FallbackWhisperZipUrls)
        {
            if (seen.Add(fb))
                candidates.Add((fb, null));
        }
        return candidates;
    }

    private async Task DownloadFileAsync(string url, string destinationPath, long minBytes, long maxBytes, IProgress<string>? progress, string label, CancellationToken ct)
    {
        using var resp = await GetWithValidatedRedirectsAsync(url, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        long? total = resp.Content.Headers.ContentLength;
        if (total > maxBytes)
            throw new IOException($"Remote file '{label}' exceeds maximum allowed size.");

        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        using var readCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var dst = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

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
        if (_disposed) return;
        _disposed = true;
        try { _disposeCts.Cancel(); } catch (ObjectDisposedException) { }
        bool locked = false;
        try { locked = _inferenceLock.Wait(500); } catch (ObjectDisposedException) { }
        if (locked)
        {
            try
            {
                StopResidentServer();
            }
            finally
            {
                try { _inferenceLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
        else
        {
            StopResidentServer();
        }
        _http.Dispose();
        _localHttp.Dispose();
    }
}
