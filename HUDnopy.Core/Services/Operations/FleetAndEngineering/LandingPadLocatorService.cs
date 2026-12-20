// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Operations/FleetAndEngineering/LandingPadLocatorService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Maps Elite Dangerous starport landing pad numbers (1-45) to
//              clock orientation, bay depth, pad size, and visual layout cues.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace HUDnopy.Services;

/// <summary>
/// Spatial metadata for a standard starport landing pad inside a Coriolis/Orbis/Ocellus bay.
/// </summary>
public sealed record LandingPadInfo(
    int PadNumber,
    int ClockHour,
    int DepthRow,
    string PadSize,
    bool IsStandardStarport)
{
    /// <summary>
    /// Formats a localized directional summary (clock position, depth row, and pad size).
    /// </summary>
    public string FormatGuidance(string? language)
    {
        string lang = language ?? "";
        bool isEs = lang.StartsWith("es", StringComparison.OrdinalIgnoreCase);
        bool isFr = lang.StartsWith("fr", StringComparison.OrdinalIgnoreCase);
        bool isDe = lang.StartsWith("de", StringComparison.OrdinalIgnoreCase);
        bool isRu = lang.StartsWith("ru", StringComparison.OrdinalIgnoreCase);
        bool isPt = lang.StartsWith("pt", StringComparison.OrdinalIgnoreCase);

        if (!IsStandardStarport)
        {
            return isEs ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Plataforma {PadNumber}") :
                   isFr ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Plateforme {PadNumber}") :
                   isDe ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Landeplatz {PadNumber}") :
                   isRu ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Площадка {PadNumber}") :
                   isPt ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Plataforma {PadNumber}") :
                          string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Landing Pad {PadNumber}");
        }

        string depth = DepthRow switch
        {
            1 => isEs ? "Entrada (delante)" : isFr ? "Entrée (avant)" : isDe ? "Eingang (vorne)" : isRu ? "У входа (ближняя)" : isPt ? "Entrada (frente)" : "Near entrance (front)",
            2 => isEs ? "Mitad delantera" : isFr ? "Milieu avant" : isDe ? "Vordere Mitte" : isRu ? "Ближе к входу" : isPt ? "Meio-frente" : "Mid-front",
            3 => isEs ? "Mitad trasera" : isFr ? "Milieu arrière" : isDe ? "Hintere Mitte" : isRu ? "Ближе к концу" : isPt ? "Meio-fundo" : "Mid-back",
            _ => isEs ? "Fondo (atrás)" : isFr ? "Fond (arrière)" : isDe ? "Hinten (Ende)" : isRu ? "В глубине (дальняя)" : isPt ? "Fundo (atrás)" : "Far end (back)"
        };

        string clock = isEs ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"a las {ClockHour}") :
                       isFr ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"à {ClockHour} h") :
                       isDe ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"auf {ClockHour} Uhr") :
                       isRu ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"на {ClockHour} часов") :
                       isPt ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"às {ClockHour}h") :
                              string.Create(System.Globalization.CultureInfo.InvariantCulture, $"at {ClockHour} o'clock");

        return isRu
            ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Площадка {PadNumber} ({PadSize}) — {clock}, {depth}")
            : string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Pad {PadNumber} ({PadSize}) — {clock}, {depth}");
    }

    /// <summary>
    /// Builds a compact visual bay diagram highlighting the target depth row (1=entrance .. 4=back).
    /// </summary>
    public string BuildBayIndicator()
    {
        if (!IsStandardStarport)
            return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"[ PAD {PadNumber:00} ]");

        string[] rows = { "·", "·", "·", "·" };
        int idx = Math.Clamp(DepthRow - 1, 0, 3);
        rows[idx] = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"[{PadNumber:00}]");
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"MAILSLOT ▸ {rows[0]}  {rows[1]}  {rows[2]}  {rows[3]} ◂ BACK  |  CLOCK: {ClockHour:00}h  |  SIZE: {PadSize}");
    }
}

/// <summary>
/// Resolves Elite Dangerous landing pad positions inside standard rotational starports.
/// </summary>
public static class LandingPadLocatorService
{
    // Official 45-pad Coriolis/Orbis/Ocellus docking bay layout (green light on starboard/right):
    // Clock hour (1-12), depth row (1=front/mailslot .. 4=back), size (S/M/L).
    private static readonly System.Collections.Frozen.FrozenDictionary<int, (int Clock, int Depth, string Size)> StarportPads =
        System.Collections.Frozen.FrozenDictionary.ToFrozenDictionary(new Dictionary<int, (int Clock, int Depth, string Size)>
    {
        // Canonical 4, 4, 2, 5 pad-per-column layout across three 120-degree sectors
        [1] = (6, 1, "S"),  [2] = (6, 2, "L"),  [3] = (6, 3, "M"),  [4] = (6, 4, "S"),
        [5] = (7, 1, "S"),  [6] = (7, 2, "M"),  [7] = (7, 3, "S"),  [8] = (7, 4, "S"),
        [9] = (8, 1, "L"),  [10] = (8, 3, "L"),
        [11] = (9, 1, "M"), [12] = (9, 2, "S"), [13] = (9, 2, "S"), [14] = (9, 3, "S"), [15] = (9, 4, "M"),
        [16] = (10, 1, "S"), [17] = (10, 2, "L"), [18] = (10, 3, "M"), [19] = (10, 4, "S"),
        [20] = (11, 1, "S"), [21] = (11, 2, "M"), [22] = (11, 3, "S"), [23] = (11, 4, "S"),
        [24] = (12, 1, "L"), [25] = (12, 3, "L"),
        [26] = (1, 1, "M"),  [27] = (1, 2, "S"),  [28] = (1, 2, "S"),  [29] = (1, 3, "S"),  [30] = (1, 4, "M"),
        [31] = (2, 1, "S"),  [32] = (2, 2, "L"),  [33] = (2, 3, "M"),  [34] = (2, 4, "S"),
        [35] = (3, 1, "S"),  [36] = (3, 2, "M"),  [37] = (3, 3, "S"),  [38] = (3, 4, "S"),
        [39] = (4, 1, "L"),  [40] = (4, 3, "L"),
        [41] = (5, 1, "M"),  [42] = (5, 2, "S"),  [43] = (5, 2, "S"),  [44] = (5, 3, "S"),  [45] = (5, 4, "M"),
    });

    /// <summary>
    /// Returns spatial guidance for the assigned landing pad and station type.
    /// </summary>
    public static LandingPadInfo Resolve(int padNumber, string? stationType)
    {
        bool isLargeStarport = !string.IsNullOrWhiteSpace(stationType) && (
            stationType.Contains("Coriolis", StringComparison.OrdinalIgnoreCase) ||
            stationType.Contains("Orbis", StringComparison.OrdinalIgnoreCase) ||
            stationType.Contains("Ocellus", StringComparison.OrdinalIgnoreCase) ||
            stationType.Contains("Asteroid", StringComparison.OrdinalIgnoreCase) ||
            stationType.Contains("Bernal", StringComparison.OrdinalIgnoreCase));

        if (isLargeStarport && StarportPads.TryGetValue(padNumber, out var pad))
            return new LandingPadInfo(padNumber, pad.Clock, pad.Depth, pad.Size, true);

        return new LandingPadInfo(padNumber, 12, 1, "?", false);
    }
}
