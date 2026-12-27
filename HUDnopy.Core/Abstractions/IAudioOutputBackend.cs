// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Abstractions/IAudioOutputBackend.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Cross-platform local audio output and radio stream decoder
//              boundary (WASAPI/MediaFoundation on Windows, PulseAudio/ffmpeg on Linux).
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using HUDnopy.Services;
using NAudio.Wave;

namespace HUDnopy.Abstractions;

/// <summary>
/// Optional contract for blocking <see cref="WaveStream"/> decoders (such as an
/// external <c>ffmpeg</c> pipe) that must be interrupted before stopping the output sink.
/// </summary>
public interface IAbortableWaveStream
{
    /// <summary>
    /// Immediately interrupts any blocked read operations on this stream without waiting for
    /// downstream playback threads to exit. Must be safe to call multiple times.
    /// </summary>
    void Abort();
}

/// <summary>
/// Platform boundary for enumerating audio output devices, creating local PCM playback
/// sinks, and decoding live internet radio streams into <see cref="WaveStream"/>.
/// </summary>
public interface IAudioOutputBackend
{
    /// <summary>Gets whether local PCM audio output playback is supported and available on this host.</summary>
    bool IsSupported { get; }

    /// <summary>Gets whether live internet radio stream decoding (e.g. MP3/AAC over HTTPS) is supported on this host.</summary>
    bool IsStreamDecoderSupported { get; }

    /// <summary>Enumerates available audio output devices, always prepending the system default entry.</summary>
    IReadOnlyList<AudioDeviceOption> GetOutputDevices(string defaultLabel = "System Default");

    /// <summary>Creates and initializes an <see cref="IWavePlayer"/> bound to <paramref name="source"/>.</summary>
    IWavePlayer CreateAndInitOutputPlayer(
        ISampleProvider source,
        int latencyMs = 80,
        string? deviceId = null,
        bool allowDefaultFallback = true);

    /// <summary>
    /// Creates a <see cref="WaveStream"/> decoding a validated HTTP(S) radio stream URL.
    /// On platforms without native HTTP media foundations (e.g. Linux), callers supply an
    /// already-validated <paramref name="validatedHttpStream"/> (and optional <paramref name="ownedHttpResource"/>)
    /// so external decoders never perform unvalidated network requests or redirects.
    /// </summary>
    WaveStream CreateRadioStreamReader(
        string resolvedStreamUrl,
        Stream? validatedHttpStream = null,
        IDisposable? ownedHttpResource = null);
}
