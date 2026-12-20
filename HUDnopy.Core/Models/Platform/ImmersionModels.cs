// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Platform/ImmersionModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Models for automated screenshot conversion history and commander logbook entries.
// -----------------------------------------------------------------------------

using System;

namespace HUDnopy.Models;

/// <summary>
/// Record of an Elite Dangerous BMP screenshot converted and catalogued by ScreenshotManagerService.
/// </summary>
public sealed record ProcessedScreenshotItem(
    DateTimeOffset TimestampUtc,
    string SourceFileName,
    string OutputPath,
    string OutputFileName,
    string Format,
    string SystemName,
    string BodyName,
    double? Latitude,
    double? Longitude,
    long OriginalBytes,
    long ConvertedBytes,
    int SavedPercent,
    bool DeletedOriginal);

/// <summary>
/// Persisted Commander Logbook entry in both Markdown and Inara-compatible BBCode formats.
/// </summary>
public sealed record CommanderLogbookEntry(
    string Id,
    DateTimeOffset CreatedUtc,
    string Scope,
    string Title,
    string Period,
    int SystemsVisited,
    int TotalJumps,
    double TotalDistanceLy,
    bool IsAiNarrative,
    string Markdown,
    string InaraBbCode);
