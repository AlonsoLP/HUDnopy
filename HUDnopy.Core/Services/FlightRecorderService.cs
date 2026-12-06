// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/FlightRecorderService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Compressed GZip NDJSON telemetry recorder (.hudrec.gz) and offline
//              multi-speed replay engine (1x/2x/5x) isolated from external uploads.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Models;

namespace HUDnopy.Services;

public sealed record FlightRecorderStatus(
    bool IsRecording,
    bool IsReplaying,
    bool IsPaused,
    double SpeedMultiplier,
    int FramesRecorded,
    int ReplayFrameIndex,
    int ReplayTotalFrames,
    string ActiveFileName,
    string StatusText);

internal sealed class RecordedTelemetryFrame
{
    [JsonPropertyName("dtMs")]
    public long DtMs { get; set; }
    [JsonPropertyName("kind")]
    public string Kind { get; set; } = "";
    [JsonPropertyName("raw")]
    public string Raw { get; set; } = "";
}

/// <summary>
/// Records live Status, Cargo, and Journal telemetry into compact <c>.hudrec.gz</c> files
/// and replays them offline at 1x, 2x, or 5x speed with external uploaders blocked.
/// </summary>
public sealed class FlightRecorderService : IDisposable
{
    public const int MaxFramesPerSession = 500_000;
    public const long MaxReplayDecompressedBytes = 100L * 1024 * 1024;
    private const int MaxFrameWaitMs = 2000;

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly string _recordingsDir;
    private readonly Lock _syncLock = new();

    private StreamWriter? _recWriter;
    private GZipStream? _recGzip;
    private FileStream? _recFileStream;
    private string _recTempPath = "";
    private string _recFinalPath = "";
    private Stopwatch? _recWatch;
    private long _lastRecFrameMs;
    private int _framesRecorded;

    private CancellationTokenSource? _replayCts;
    private Task? _replayTask;
    private int _replayPaused;
    private long _speedBits = BitConverter.DoubleToInt64Bits(1.0);
    private int _replayIndex;
    private int _replayTotal;
    private string _activeFileName = "";
    private string _statusText = "Recorder idle";
    private int _disposed;

    public event Action? StatusChanged;

    public FlightRecorderService(
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents,
        string? recordingsDir = null)
    {
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _recordingsDir = string.IsNullOrWhiteSpace(recordingsDir)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "HUDnopy",
                "Recordings")
            : recordingsDir;

        _gameEvents.JournalEventReceived += OnJournalEventReceived;
        _fileWatcher.RawSnapshotCaptured += OnRawSnapshotCaptured;
    }

    public string RecordingsDirectory => _recordingsDir;

    public FlightRecorderStatus GetStatus()
    {
        lock (_syncLock)
        {
            return new FlightRecorderStatus(
                IsRecording: _recWriter is not null,
                IsReplaying: _replayCts is not null && !(_replayTask?.IsCompleted ?? true),
                IsPaused: Volatile.Read(ref _replayPaused) != 0,
                SpeedMultiplier: BitConverter.Int64BitsToDouble(Volatile.Read(ref _speedBits)),
                FramesRecorded: _framesRecorded,
                ReplayFrameIndex: _replayIndex,
                ReplayTotalFrames: _replayTotal,
                ActiveFileName: _activeFileName,
                StatusText: _statusText);
        }
    }

    public (bool Success, string Message, string FilePath) StartRecording(string? outputPath = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Recorder disposed.", "");

        StopReplay();

        string finalPath = string.IsNullOrWhiteSpace(outputPath)
            ? Path.Combine(_recordingsDir, $"HUDnopy_{DateTime.Now:yyyyMMdd_HHmmss}.hudrec.gz")
            : outputPath;

        try
        {
            string? dir = Path.GetDirectoryName(finalPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            lock (_syncLock)
            {
                if (_recWriter is not null)
                    return (true, $"Already recording to {Path.GetFileName(_recFinalPath)}.", _recFinalPath);

                _recFinalPath = finalPath;
                _recTempPath = finalPath + ".tmp";
                _recFileStream = new FileStream(_recTempPath, FileMode.Create, FileAccess.Write, FileShare.Read);
                _recGzip = new GZipStream(_recFileStream, CompressionLevel.Optimal, leaveOpen: false);
                _recWriter = new StreamWriter(_recGzip, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                _recWatch = Stopwatch.StartNew();
                _lastRecFrameMs = 0;
                _framesRecorded = 0;
                _activeFileName = Path.GetFileName(finalPath);
                _statusText = $"Recording → {_activeFileName}";
            }

            StatusChanged?.Invoke();
            return (true, $"Recording started ({Path.GetFileName(finalPath)}).", finalPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            CleanupRecordingStreams(commit: false);
            return (false, $"Recording failed to start: {ex.Message}", "");
        }
    }

    public (bool Success, string FilePath, int FramesRecorded) StopRecording()
    {
        string finalPath;
        int frames;
        lock (_syncLock)
        {
            if (_recWriter is null)
                return (false, "", 0);
            finalPath = _recFinalPath;
            frames = _framesRecorded;
        }

        CleanupRecordingStreams(commit: true);
        lock (_syncLock)
            _statusText = $"Saved {Path.GetFileName(finalPath)} ({frames} frames)";
        StatusChanged?.Invoke();
        return (true, finalPath, frames);
    }

    public async Task<(bool Success, string Message)> StartReplayAsync(string inputPath, double speedMultiplier = 1.0)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Recorder disposed.");
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
            return (false, "Recording file not found.");

        StopRecording();
        StopReplay();

        List<RecordedTelemetryFrame> frames;
        try
        {
            frames = await Task.Run(() => ReadFramesBounded(inputPath)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return (false, $"Invalid recording: {ex.Message}");
        }

        if (frames.Count == 0)
            return (false, "Recording contains 0 telemetry frames.");

        SetReplaySpeed(speedMultiplier);
        Volatile.Write(ref _replayPaused, 0);

        CancellationTokenSource cts;
        lock (_syncLock)
        {
            _replayCts = new CancellationTokenSource();
            cts = _replayCts;
            _replayIndex = 0;
            _replayTotal = frames.Count;
            _activeFileName = Path.GetFileName(inputPath);
            _statusText = $"Replaying {_activeFileName} ({frames.Count} frames)";
            _fileWatcher.SetReplayMode(true);
            _replayTask = Task.Run(() => RunReplayLoopAsync(frames, cts.Token));
        }

        StatusChanged?.Invoke();
        return (true, $"Replay started: {Path.GetFileName(inputPath)} ({frames.Count} frames).");
    }

    public void PauseReplay()
    {
        Volatile.Write(ref _replayPaused, 1);
        lock (_syncLock)
            _statusText = $"Paused ({_replayIndex}/{_replayTotal})";
        StatusChanged?.Invoke();
    }

    public void ResumeReplay()
    {
        Volatile.Write(ref _replayPaused, 0);
        lock (_syncLock)
            _statusText = $"Replaying {_activeFileName} ({_replayIndex}/{_replayTotal})";
        StatusChanged?.Invoke();
    }

    public void SetReplaySpeed(double speedMultiplier)
    {
        double clamped = speedMultiplier switch
        {
            >= 4.5 => 5.0,
            >= 1.8 => 2.0,
            _ => 1.0
        };
        Volatile.Write(ref _speedBits, BitConverter.DoubleToInt64Bits(clamped));
        StatusChanged?.Invoke();
    }

    public void StopReplay()
    {
        CancellationTokenSource? cts;
        Task? task;
        lock (_syncLock)
        {
            cts = _replayCts;
            task = _replayTask;
            _replayCts = null;
            _replayTask = null;
            Volatile.Write(ref _replayPaused, 0);
        }

        if (cts is not null)
        {
            try { cts.Cancel(); } catch (ObjectDisposedException) { }
            if (task is not null)
            {
                try { task.Wait(TimeSpan.FromSeconds(2)); } catch { }
            }
            try { cts.Dispose(); } catch { }
        }

        if (_fileWatcher.IsReplayMode)
            _fileWatcher.SetReplayMode(false);

        lock (_syncLock)
        {
            _replayIndex = 0;
            _replayTotal = 0;
            if (_recWriter is null)
                _statusText = "Recorder idle";
        }
        StatusChanged?.Invoke();
    }

    private async Task RunReplayLoopAsync(List<RecordedTelemetryFrame> frames, CancellationToken ct)
    {
        try
        {
            for (int i = 0; i < frames.Count; i++)
            {
                ct.ThrowIfCancellationRequested();

                while (Volatile.Read(ref _replayPaused) != 0)
                    await Task.Delay(50, ct).ConfigureAwait(false);

                var frame = frames[i];
                if (i > 0 && frame.DtMs > 0)
                {
                    double speed = BitConverter.Int64BitsToDouble(Volatile.Read(ref _speedBits));
                    int delayMs = (int)Math.Clamp(frame.DtMs / Math.Max(0.25, speed), 0, MaxFrameWaitMs);
                    if (delayMs > 0)
                        await Task.Delay(delayMs, ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                _fileWatcher.InjectReplayFrame(frame.Kind, frame.Raw);

                lock (_syncLock)
                {
                    _replayIndex = i + 1;
                    _statusText = $"Replaying {_activeFileName} ({_replayIndex}/{_replayTotal})";
                }
                if (i == 0 || i == frames.Count - 1 || (i & 3) == 0)
                    StatusChanged?.Invoke();
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("FlightRecorder", $"Replay stopped on error: {ex.Message}");
        }
        finally
        {
            if (_fileWatcher.IsReplayMode && Volatile.Read(ref _disposed) == 0)
                _fileWatcher.SetReplayMode(false);

            lock (_syncLock)
            {
                if (_replayCts is not null && _replayCts.Token == ct)
                {
                    _replayCts = null;
                    _replayTask = null;
                }
                _statusText = $"Replay complete ({_activeFileName})";
            }
            if (Volatile.Read(ref _disposed) == 0)
                StatusChanged?.Invoke();
        }
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || gameEvent.IsHistorical)
            return;
        TryWriteFrame("Journal", gameEvent.Data.GetRawText());
    }

    private void OnRawSnapshotCaptured(string kind, string rawJson)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        TryWriteFrame(kind, rawJson);
    }

    private void TryWriteFrame(string kind, string rawJson)
    {
        if (string.IsNullOrWhiteSpace(kind) || string.IsNullOrWhiteSpace(rawJson))
            return;

        lock (_syncLock)
        {
            if (_recWriter is null || _recWatch is null || _framesRecorded >= MaxFramesPerSession)
                return;

            long nowMs = _recWatch.ElapsedMilliseconds;
            long dtMs = Math.Max(0, nowMs - _lastRecFrameMs);
            _lastRecFrameMs = nowMs;

            string line = JsonSerializer.Serialize(new RecordedTelemetryFrame
            {
                DtMs = dtMs,
                Kind = kind,
                Raw = rawJson
            });
            _recWriter.WriteLine(line);
            _framesRecorded++;
        }
    }

    private static List<RecordedTelemetryFrame> ReadFramesBounded(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var reader = new StreamReader(gz, Encoding.UTF8);

        var frames = new List<RecordedTelemetryFrame>();
        long totalChars = 0;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            totalChars += line.Length + 1;
            if (totalChars > MaxReplayDecompressedBytes || frames.Count >= MaxFramesPerSession)
                throw new InvalidDataException("Recording file exceeds maximum safety limits.");
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var frame = JsonSerializer.Deserialize<RecordedTelemetryFrame>(line);
            if (frame is not null && !string.IsNullOrWhiteSpace(frame.Kind) && !string.IsNullOrWhiteSpace(frame.Raw))
                frames.Add(frame);
        }
        return frames;
    }

    private void CleanupRecordingStreams(bool commit)
    {
        string tempPath = "";
        string finalPath = "";

        lock (_syncLock)
        {
            try { _recWriter?.Flush(); } catch { }
            try { _recWriter?.Dispose(); } catch { }
            try { _recGzip?.Dispose(); } catch { }
            try { _recFileStream?.Dispose(); } catch { }
            _recWriter = null;
            _recGzip = null;
            _recFileStream = null;
            _recWatch = null;
            tempPath = _recTempPath;
            finalPath = _recFinalPath;
            _recTempPath = "";
        }

        if (!string.IsNullOrEmpty(tempPath) && File.Exists(tempPath))
        {
            try
            {
                if (commit && !string.IsNullOrEmpty(finalPath))
                    File.Move(tempPath, finalPath, overwrite: true);
                else
                    File.Delete(tempPath);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("FlightRecorder", $"Failed finalizing recording file: {ex.Message}");
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
        _fileWatcher.RawSnapshotCaptured -= OnRawSnapshotCaptured;
        StopReplay();
        CleanupRecordingStreams(commit: true);
    }
}
