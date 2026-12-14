// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Abstractions/IDiscoveryCardRenderer.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Headless abstraction for compositing telemetry Discovery Card
//              PNG overlays in the Desktop shell without WPF coupling in Core.
// -----------------------------------------------------------------------------

using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Renders a PNG Discovery Card combining an Elite screenshot with live exploration telemetry.
/// </summary>
public interface IDiscoveryCardRenderer
{
    bool RenderDiscoveryCard(
        string sourceImagePath,
        string outputPngPath,
        DiscoveryCardOverlayData overlay,
        out string errorMessage);
}
