// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Abstractions/ICommanderScopedService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Contract for stateful services that persist per-commander data
//              inside isolated commander FID directories.
// -----------------------------------------------------------------------------

namespace HUDnopy.Services;

/// <summary>
/// Stateful service that switches its active persistence directory when the active commander FID changes.
/// </summary>
public interface ICommanderScopedService
{
    void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false);
}
