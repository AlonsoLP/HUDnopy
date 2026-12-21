// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Abstractions/IInputInjector.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Cross-platform game input injection boundary (Win32 SendInput, Linux uinput/ydotool/xdotool).
// -----------------------------------------------------------------------------

using System.Threading;
using System.Threading.Tasks;

namespace HUDnopy.Abstractions;

/// <summary>
/// Platform boundary for emitting hardware key shortcuts and Unicode chat text to the game window.
/// </summary>
public interface IInputInjector
{
    /// <summary>Gets whether input injection is supported and available on the active OS/session.</summary>
    bool IsSupported { get; }

    /// <summary>Returns true when a target game window can currently receive injected input.</summary>
    bool IsGameWindowAvailable();

    /// <summary>Emits a key combination (e.g., <c>Ctrl+Alt+O</c> or <c>Key_L</c>) held for <paramref name="holdMs"/>.</summary>
    Task<bool> SendKeyComboAsync(string keySpec, int holdMs, CancellationToken ct = default);

    /// <summary>Types sanitized Unicode text into the active game comms input.</summary>
    Task<bool> SendUnicodeTextAsync(string text, CancellationToken ct = default);
}
