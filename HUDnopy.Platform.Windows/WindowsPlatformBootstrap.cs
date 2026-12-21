// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Platform.Windows/WindowsPlatformBootstrap.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Registers all Windows OS adapters into HUDnopy.Core PlatformServices.
// -----------------------------------------------------------------------------

using HUDnopy.Abstractions;

namespace HUDnopy.Platform.Windows;

/// <summary>
/// Composition helper that wires native Windows platform adapters into <see cref="PlatformServices"/>.
/// </summary>
public static class WindowsPlatformBootstrap
{
    /// <summary>Registers Windows DPAPI, CurrentUser cert store, input injector, and path resolver.</summary>
    public static void Register()
    {
        PlatformServices.SecretProtector = new WindowsDpapiSecretProtector();
        PlatformServices.CertificateTrustStore = new WindowsCertificateTrustStore();
        PlatformServices.InputInjector = new WindowsInputInjector();
        PlatformServices.ElitePathResolver = new WindowsElitePathResolver();
    }
}
