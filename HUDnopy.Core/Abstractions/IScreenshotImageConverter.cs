// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Abstractions/IScreenshotImageConverter.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Headless abstraction for converting Elite Dangerous BMP screenshots
//              with embedded telemetry metadata (implemented via WPF/WIC in desktop UI).
// -----------------------------------------------------------------------------

using System;

namespace HUDnopy.Services;

/// <summary>
/// Telemetry metadata embedded into converted screenshot files when supported by the output format.
/// </summary>
public sealed record ScreenshotMetadata(
    string SystemName,
    string BodyName,
    string CommanderName,
    string ShipName,
    double? Latitude,
    double? Longitude,
    DateTimeOffset TimestampUtc);

/// <summary>
/// Headless abstraction for converting Elite Dangerous BMP screenshots to PNG or JPEG.
/// </summary>
public interface IScreenshotImageConverter
{
    /// <summary>
    /// Converts <paramref name="sourceBmpPath"/> to <paramref name="targetPath"/> in the requested format ("png" or "jpg").
    /// </summary>
    bool ConvertBmp(
        string sourceBmpPath,
        string targetPath,
        string format,
        int jpegQuality,
        ScreenshotMetadata metadata,
        out string errorMessage);
}
