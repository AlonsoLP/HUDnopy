// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Abstractions/IElitePathResolver.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Cross-platform resolver for Elite Dangerous Journal, Bindings,
//              and Screenshots directories (native Windows or Steam/Proton).
// -----------------------------------------------------------------------------

namespace HUDnopy.Abstractions;

/// <summary>
/// Platform boundary for discovering default Elite Dangerous data directories across
/// native Windows installations and Linux/SteamOS Proton prefixes.
/// </summary>
public interface IElitePathResolver
{
    /// <summary>Gets whether the resolved directories point to a Steam/Proton compatibility prefix.</summary>
    bool IsSteamProtonEnvironment { get; }

    /// <summary>Returns the default Elite Dangerous player Journal directory.</summary>
    string GetDefaultJournalPath();

    /// <summary>Returns the default Elite Dangerous control bindings directory (<c>Options/Bindings</c>).</summary>
    string GetDefaultBindingsPath();

    /// <summary>Returns the default Elite Dangerous screenshots directory.</summary>
    string GetDefaultScreenshotsPath();
}
