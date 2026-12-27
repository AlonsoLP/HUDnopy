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
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Whisper.net;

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
    private const int TargetSampleRate = 16000;
    private const int MaxAudioSamples16k = TargetSampleRate * 60; // 60 s cap

    private static readonly char[] TranscriptWhitespaceChars = ['\r', '\n', '\t', ' '];

    private readonly string _rootDir;
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _installLock = new(1, 1);
    private readonly SemaphoreSlim _inferenceLock = new(1, 1);
    private readonly CancellationTokenSource _disposeCts = new();
    private WhisperFactory? _cachedFactory;
    private string _loadedModelId = "";
    private sealed record ModelInstalledCacheEntry(string ModelId, bool Installed, long ExpiresTick);
    private ModelInstalledCacheEntry? _modelCheckCache;
    private int _evictRequested;
    private int _disposed;
    private bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    [GeneratedRegex(@"\[[^\]]*\]|\([^\)]*\)", RegexOptions.CultureInvariant)]
    private static partial Regex BracketNoiseRegex();

    public WhisperSttService(string? customRootDir = null)
    {
        _rootDir = string.IsNullOrWhiteSpace(customRootDir)
            ? HttpClientHeaderDefaults.GetLocalDataPath("whisper")
            : customRootDir;
        _http = HttpClientHeaderDefaults.CreateHttpClient(TimeSpan.FromMinutes(5), allowAutoRedirect: false);
    }

    public string GetModelPath(string modelId)
    {
        var info = ResolveModel(modelId);
        return Path.Combine(_rootDir, "models", info.FileName);
    }

    /// <summary>
    /// Returns <c>true</c> because the cross-platform <c>Whisper.net</c> native runtime ships with HUDnopy.
    /// </summary>
    public bool IsEngineInstalled() => true;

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
        else
        {
            Volatile.Write(ref _evictRequested, 1);
        }
    }

    private void DisposeCachedFactoryLocked()
    {
        Volatile.Write(ref _evictRequested, 0);
        WhisperFactory? factory = _cachedFactory;
        _cachedFactory = null;
        _loadedModelId = "";
        if (factory is not null)
        {
            try { factory.Dispose(); } catch { }
        }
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

            Directory.CreateDirectory(_rootDir);
            Directory.CreateDirectory(Path.Combine(_rootDir, "models"));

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
                    InvalidateModelInstalledCache();
                }
                catch
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    throw;
                }
            }

            if (!IsModelInstalled(model.Id))
                return (false, "Whisper installation incomplete: model not found.");

            return (true, $"Whisper offline ready ({model.Id}).");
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
            return (false, $"Whisper install error: {ex.Message}");
        }
        finally
        {
            if (lockAcquired)
                try { _installLock.Release(); } catch (ObjectDisposedException) { }
        }
    }

    /// <summary>
    /// Transcribes a PCM16 WAV buffer completely offline using the in-process <c>Whisper.net</c> runtime.
    /// Offloads all I/O, resampling, model loading, and native inference onto the thread pool so UI callers
    /// never block, enforces a 45-second inference timeout, and awaits <see cref="WhisperProcessor.DisposeAsync"/>
    /// before releasing the factory lock.
    /// </summary>
    public async Task<(bool Success, string Transcript)> TranscribeWavAsync(
        byte[] wavBytes,
        string? uiLanguage,
        string modelId,
        string? promptHint = null,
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
                return (false, "Whisper offline is not installed yet. Click 'Install Whisper' in Settings -> COVAS AI.");

            if (!TryExtractPcm16MonoFloats(wavBytes, out float[] samples16k))
                return (false, "Invalid WAV audio buffer.");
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
                return (false, "Whisper transcription timed out.");
            }

            try
            {
                if (IsDisposed)
                    return (false, "Whisper service is disposed.");

                if (_cachedFactory is null || !string.Equals(_loadedModelId, normalizedModelId, StringComparison.OrdinalIgnoreCase))
                {
                    DisposeCachedFactoryLocked();
                    _cachedFactory = WhisperFactory.FromPath(modelPath);
                    _loadedModelId = normalizedModelId;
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
                return (false, "Whisper transcription timed out.");
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("WhisperSttService", $"Whisper.net transcription failed: {ex.Message}");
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
        float[] mono = new float[totalFrames];
        for (int i = 0; i < totalFrames; i++)
        {
            int frameBase = i * bytesPerFrame;
            if (channels == 1)
            {
                mono[i] = BinaryPrimitives.ReadInt16LittleEndian(pcmSpan.Slice(frameBase, 2)) / 32768f;
            }
            else
            {
                float sum = 0f;
                for (int ch = 0; ch < channels; ch++)
                    sum += BinaryPrimitives.ReadInt16LittleEndian(pcmSpan.Slice(frameBase + (ch * 2), 2)) / 32768f;
                mono[i] = sum / channels;
            }
        }

        if (sampleRate == TargetSampleRate)
        {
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
            float s0 = mono[Math.Min(idx, totalFrames - 1)];
            float s1 = mono[Math.Min(idx + 1, totalFrames - 1)];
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

    private static bool IsAllowedDownloadUri(Uri uri)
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
