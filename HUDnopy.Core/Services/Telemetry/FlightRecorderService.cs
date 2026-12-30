// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Telemetry/FlightRecorderService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Compressed GZip NDJSON telemetry recorder (.hudrec.gz) and offline
//              multi-speed replay engine (1x/2x/5x) isolated from external uploads.
// -----------------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using HUDnopy.Localization;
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
    internal long? MaxReplayDecompressedBytesOverride { get; set; }
    private const int MaxFrameWaitMs = 2000;

    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Func<string>? _getLanguage;
    private readonly string _recordingsDir;
    private readonly Lock _syncLock = new();
    private readonly ArrayBufferWriter<byte> _recJsonBuffer = new(4096);
    private Utf8JsonWriter? _recJsonWriter;

    private GZipStream? _recGzip;
    private FileStream? _recFileStream;
    private string _recTempPath = "";
    private string _recFinalPath = "";
    private Stopwatch? _recWatch;
    private long _lastRecFrameMs;
    private int _framesRecorded;

    private CancellationTokenSource? _replayCts;
    private Task? _replayTask;
    private long _replayGeneration;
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
        string? recordingsDir = null,
        Func<string>? getLanguage = null)
    {
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _getLanguage = getLanguage;
        _recordingsDir = string.IsNullOrWhiteSpace(recordingsDir)
            ? HttpClientHeaderDefaults.GetRoamingDataPath("Recordings")
            : recordingsDir;
        _statusText = Loc("recIdleMsg");

        _gameEvents.JournalEventReceived += OnJournalEventReceived;
        _fileWatcher.RawSnapshotCaptured += OnRawSnapshotCaptured;
    }

    private string Loc(string key) =>
        SettingsTranslations.ForLanguage(_getLanguage?.Invoke() ?? "en-GB")[key];

    private string LocFmt(string key, params object[] args) =>
        string.Format(CultureInfo.InvariantCulture, Loc(key), args);

    public string RecordingsDirectory => _recordingsDir;

    public FlightRecorderStatus GetStatus()
    {
        lock (_syncLock)
        {
            bool isRecording = _recGzip is not null;
            bool isReplaying = _replayCts is not null && !(_replayTask?.IsCompleted ?? true);
            string statusText = !isRecording && !isReplaying && string.IsNullOrEmpty(_activeFileName)
                ? Loc("recIdleMsg")
                : _statusText;
            return new FlightRecorderStatus(
                IsRecording: isRecording,
                IsReplaying: isReplaying,
                IsPaused: Volatile.Read(ref _replayPaused) != 0,
                SpeedMultiplier: BitConverter.Int64BitsToDouble(Volatile.Read(ref _speedBits)),
                FramesRecorded: _framesRecorded,
                ReplayFrameIndex: _replayIndex,
                ReplayTotalFrames: _replayTotal,
                ActiveFileName: _activeFileName,
                StatusText: statusText);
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
            {
                if (JournalEventHelpers.HasReparsePointInPath(dir))
                    return (false, Loc("recSymlinkBlockedMsg"), "");
                Directory.CreateDirectory(dir);
            }
            if (JournalEventHelpers.HasReparsePointInPath(finalPath))
                return (false, Loc("recSymlinkBlockedMsg"), "");

            lock (_syncLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    return (false, "Recorder disposed.", "");
                if (_recGzip is not null)
                    return (true, LocFmt("recAlreadyRecordingFmt", Path.GetFileName(_recFinalPath)), _recFinalPath);

                _recFinalPath = finalPath;
                _recTempPath = $"{finalPath}.{Guid.NewGuid():N}.tmp";
                _recFileStream = new FileStream(_recTempPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
                _recGzip = new GZipStream(_recFileStream, CompressionLevel.Optimal, leaveOpen: false);
                _recWatch = Stopwatch.StartNew();
                _lastRecFrameMs = 0;
                _framesRecorded = 0;
                _activeFileName = Path.GetFileName(finalPath);
                _statusText = LocFmt("recRecordingToFmt", _activeFileName);
            }

            RaiseStatusChanged();
            return (true, LocFmt("recStartedFmt", Path.GetFileName(finalPath)), finalPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            CleanupRecordingStreams(commit: false);
            return (false, LocFmt("recStartFailedFmt", AppDiagnosticsLogger.SanitizeText(ex.Message)), "");
        }
    }

    public (bool Success, string FilePath, int FramesRecorded) StopRecording()
    {
        string finalPath;
        int frames;
        lock (_syncLock)
        {
            if (_recGzip is null)
                return (false, "", 0);
            finalPath = _recFinalPath;
            frames = _framesRecorded;
        }

        bool committed = CleanupRecordingStreams(commit: true);
        if (!committed)
        {
            lock (_syncLock)
                _statusText = LocFmt("recSaveFailedFmt", Path.GetFileName(finalPath));
            RaiseStatusChanged();
            return (false, "", frames);
        }

        lock (_syncLock)
            _statusText = LocFmt("recSavedFmt", Path.GetFileName(finalPath), frames);
        RaiseStatusChanged();
        return (true, finalPath, frames);
    }

    public async Task<(bool Success, string Message)> StartReplayAsync(string inputPath, double speedMultiplier = 1.0)
    {
        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Recorder disposed.");
        if (string.IsNullOrWhiteSpace(inputPath) || !File.Exists(inputPath))
            return (false, Loc("recFileNotFoundMsg"));
        if (JournalEventHelpers.HasReparsePointInPath(inputPath))
            return (false, Loc("recInvalidSymlinkMsg"));

        List<RecordedTelemetryFrame> frames;
        long maxReplayBytes = MaxReplayDecompressedBytesOverride ?? MaxReplayDecompressedBytes;
        try
        {
            frames = await Task.Run(() => ReadFramesBounded(inputPath, maxReplayBytes)).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            return (false, LocFmt("recInvalidFmt", AppDiagnosticsLogger.SanitizeText(ex.Message)));
        }

        if (frames.Count == 0)
            return (false, Loc("recZeroFramesMsg"));

        if (Volatile.Read(ref _disposed) != 0)
            return (false, "Recorder disposed.");

        StopRecording();
        StopReplay();

        SetReplaySpeed(speedMultiplier);
        Volatile.Write(ref _replayPaused, 0);

        _fileWatcher.SetReplayMode(true);

        bool started = false;
        while (true)
        {
            CancellationTokenSource? displacedCts = null;
            Task? displacedTask = null;

            lock (_syncLock)
            {
                if (Volatile.Read(ref _disposed) != 0)
                    break;

                if (_replayCts is not null)
                {
                    displacedCts = _replayCts;
                    displacedTask = _replayTask;
                    _replayCts = null;
                    _replayTask = null;
                }
                else
                {
                    var cts = new CancellationTokenSource();
                    _replayCts = cts;
                    long runId = ++_replayGeneration;
                    _replayIndex = 0;
                    _replayTotal = frames.Count;
                    _activeFileName = Path.GetFileName(inputPath);
                    _statusText = LocFmt("recReplayingFmt", _activeFileName, frames.Count);
                    _replayTask = Task.Run(() => RunReplayLoopAsync(frames, cts, runId));
                    started = true;
                    break;
                }
            }

            try { displacedCts.Cancel(); } catch (ObjectDisposedException) { }
            if (displacedTask is not null)
            {
                try { displacedTask.Wait(TimeSpan.FromSeconds(2)); } catch { }
            }
            try { displacedCts.Dispose(); } catch { }
        }

        if (!started)
        {
            _fileWatcher.SetReplayMode(false);
            return (false, "Recorder disposed.");
        }

        RaiseStatusChanged();
        return (true, LocFmt("recReplayStartedFmt", Path.GetFileName(inputPath), frames.Count));
    }

    public void PauseReplay()
    {
        lock (_syncLock)
        {
            if (_replayCts is null || (_replayTask?.IsCompleted ?? true))
                return;
            Volatile.Write(ref _replayPaused, 1);
            _statusText = LocFmt("recPausedFmt", _replayIndex, _replayTotal);
        }
        RaiseStatusChanged();
    }

    public void ResumeReplay()
    {
        lock (_syncLock)
        {
            if (_replayCts is null || (_replayTask?.IsCompleted ?? true))
                return;
            Volatile.Write(ref _replayPaused, 0);
            _statusText = LocFmt("recReplayingProgressFmt", _activeFileName, _replayIndex, _replayTotal);
        }
        RaiseStatusChanged();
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
        RaiseStatusChanged();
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
            if (_recGzip is null)
                _statusText = Loc("recIdleMsg");
        }
        if (cts is not null)
            RaiseStatusChanged();
    }

    private async Task RunReplayLoopAsync(List<RecordedTelemetryFrame> frames, CancellationTokenSource ownCts, long runId)
    {
        CancellationToken ct = ownCts.Token;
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
                    RaiseStatusChanged();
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
            bool isOwner;
            lock (_syncLock)
            {
                isOwner = _replayGeneration == runId && ReferenceEquals(_replayCts, ownCts);
                if (isOwner)
                {
                    _replayCts = null;
                    _replayTask = null;
                    Volatile.Write(ref _replayPaused, 0);
                    _statusText = $"Replay complete ({_activeFileName})";
                }
            }
            if (isOwner)
            {
                try { ownCts.Dispose(); } catch { }
                if (_fileWatcher.IsReplayMode && Volatile.Read(ref _disposed) == 0)
                    _fileWatcher.SetReplayMode(false);
                RaiseStatusChanged();
            }
        }
    }

    private void RaiseStatusChanged()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;
        var handler = StatusChanged;
        if (handler is null)
            return;
        foreach (Action subscriber in Delegate.EnumerateInvocationList(handler))
        {
            try { subscriber(); }
            catch { }
        }
    }

    private void OnJournalEventReceived(GameJournalEvent gameEvent)
    {
        if (Volatile.Read(ref _disposed) != 0 || gameEvent.IsHistorical || gameEvent.IsReplay)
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
            if (_recGzip is null || _recWatch is null || _framesRecorded >= MaxFramesPerSession)
                return;

            long nowMs = _recWatch.ElapsedMilliseconds;
            long dtMs = Math.Max(0, nowMs - _lastRecFrameMs);
            _lastRecFrameMs = nowMs;

            try
            {
                _recJsonBuffer.Clear();
                if (_recJsonWriter is null)
                    _recJsonWriter = new Utf8JsonWriter(_recJsonBuffer);
                else
                    _recJsonWriter.Reset(_recJsonBuffer);

                _recJsonWriter.WriteStartObject();
                _recJsonWriter.WriteNumber("dtMs", dtMs);
                _recJsonWriter.WriteString("kind", kind);
                _recJsonWriter.WriteString("raw", rawJson);
                _recJsonWriter.WriteEndObject();
                _recJsonWriter.Flush();

                _recGzip.Write(_recJsonBuffer.WrittenSpan);
                _recGzip.WriteByte((byte)'\n');
                _framesRecorded++;
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                AppDiagnosticsLogger.Warn("FlightRecorder", $"Failed writing frame: {ex.Message}");
            }
        }
    }

    private static List<RecordedTelemetryFrame> ReadFramesBounded(string path, long maxReplayBytes)
    {
        if (JournalEventHelpers.HasReparsePointInPath(path))
            throw new IOException("Refusing to read symbolic link recording file.");

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var gz = new GZipStream(fs, CompressionMode.Decompress);
        using var bounded = new BoundedReadStream(gz, maxReplayBytes);
        using var reader = new StreamReader(bounded, Encoding.UTF8);

        var frames = new List<RecordedTelemetryFrame>();
        long totalChars = 0;
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            totalChars += line.Length + 1;
            if (totalChars > maxReplayBytes || frames.Count >= MaxFramesPerSession)
                throw new InvalidDataException("Recording file exceeds maximum safety limits.");
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var frame = JsonSerializer.Deserialize<RecordedTelemetryFrame>(line);
            if (frame is not null && !string.IsNullOrWhiteSpace(frame.Kind) && !string.IsNullOrWhiteSpace(frame.Raw))
                frames.Add(frame);
        }
        return frames;
    }

    private sealed class BoundedReadStream : Stream
    {
        private readonly Stream _inner;
        private readonly long _maxBytes;
        private long _bytesRead;

        public BoundedReadStream(Stream inner, long maxBytes)
        {
            _inner = inner;
            _maxBytes = maxBytes;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => _bytesRead;
            set => throw new NotSupportedException();
        }

        public override void Flush() => _inner.Flush();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count)
        {
            int read = _inner.Read(buffer, offset, count);
            TrackBytes(read);
            return read;
        }

        public override int Read(Span<byte> buffer)
        {
            int read = _inner.Read(buffer);
            TrackBytes(read);
            return read;
        }

        private void TrackBytes(int read)
        {
            if (read <= 0)
                return;
            _bytesRead += read;
            if (_bytesRead > _maxBytes)
                throw new InvalidDataException("Recording file exceeds maximum safety limits.");
        }
    }

    private bool CleanupRecordingStreams(bool commit)
    {
        string tempPath = "";
        string finalPath = "";
        bool committed = !commit;

        lock (_syncLock)
        {
            try { _recGzip?.Flush(); } catch { }
            try { _recGzip?.Dispose(); } catch { }
            try { _recFileStream?.Dispose(); } catch { }
            _recJsonWriter?.Dispose();
            _recJsonWriter = null;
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
                {
                    if (JournalEventHelpers.HasReparsePointInPath(finalPath))
                    {
                        AppDiagnosticsLogger.Warn("FlightRecorder", $"Refusing to overwrite symbolic link '{finalPath}'.");
                        File.Delete(tempPath);
                    }
                    else
                    {
                        File.Move(tempPath, finalPath, overwrite: true);
                        committed = true;
                    }
                }
                else
                {
                    File.Delete(tempPath);
                }
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("FlightRecorder", $"Failed finalizing recording file: {ex.Message}");
            }
            finally
            {
                try
                {
                    if (File.Exists(tempPath))
                        File.Delete(tempPath);
                }
                catch { }
            }
        }

        return committed;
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
