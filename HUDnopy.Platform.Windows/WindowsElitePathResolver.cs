// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Platform.Windows/WindowsElitePathResolver.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Native Windows resolver for Elite Dangerous Journal, Bindings, and Screenshots paths.
// -----------------------------------------------------------------------------

using System;
using System.IO;
using HUDnopy.Abstractions;

namespace HUDnopy.Platform.Windows;

/// <summary>
/// Resolves standard native Windows directories used by Elite Dangerous.
/// </summary>
public sealed class WindowsElitePathResolver : IElitePathResolver
{
    /// <inheritdoc />
    public bool IsSteamProtonEnvironment => false;

    /// <inheritdoc />
    public string GetDefaultJournalPath()
    {
        string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(userProfile, "Saved Games", "Frontier Developments", "Elite Dangerous");
    }

    /// <inheritdoc />
    public string GetDefaultBindingsPath()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Frontier Developments", "Elite Dangerous", "Options", "Bindings");
    }

    /// <inheritdoc />
    public string GetDefaultScreenshotsPath()
    {
        string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        return Path.Combine(pictures, "Frontier Developments", "Elite Dangerous");
    }
}
