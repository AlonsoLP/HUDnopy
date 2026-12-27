// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Platform.Linux/LinuxPlatformBootstrap.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Registers all Linux/SteamOS OS adapters into HUDnopy.Core PlatformServices.
// -----------------------------------------------------------------------------

using System;
using HUDnopy.Abstractions;

namespace HUDnopy.Platform.Linux;

/// <summary>
/// Composition helper that wires Linux/SteamOS platform adapters into <see cref="PlatformServices"/>.
/// </summary>
public static class LinuxPlatformBootstrap
{
    /// <summary>Registers AES-256-GCM keystore, NSS cert store, uinput/ydotool/xdotool injector, Proton path resolver, and PulseAudio/ffmpeg audio backend.</summary>
    public static void Register()
    {
        PlatformServices.SecretProtector = new LinuxSecretProtector();
        PlatformServices.CertificateTrustStore = new LinuxCertificateTrustStore();
        var previousInjector = PlatformServices.InputInjector as IDisposable;
        PlatformServices.InputInjector = new LinuxInputInjector();
        try { previousInjector?.Dispose(); } catch { }
        PlatformServices.ElitePathResolver = new LinuxElitePathResolver();
        PlatformServices.AudioOutput = new LinuxPulseAudioOutputBackend();
    }
}
