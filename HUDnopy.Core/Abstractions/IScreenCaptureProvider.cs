// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Abstractions/IScreenCaptureProvider.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Abstraction for capturing the primary display for COVAS vision and Discord screenshots.
// -----------------------------------------------------------------------------

namespace HUDnopy.Services;

/// <summary>
/// Abstraction for capturing the primary cockpit display as a JPEG byte array.
/// </summary>
public interface IScreenCaptureProvider
{
    /// <summary>
    /// Captures the primary screen scaled down to at most <paramref name="maxWidth"/> pixels using the given JPEG quality.
    /// </summary>
    byte[]? CapturePrimaryScreenJpeg(int maxWidth = 1280, long jpegQuality = 78);
}
