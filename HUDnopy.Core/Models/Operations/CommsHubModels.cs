// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Operations/CommsHubModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Domain models for live ReceiveText chat translation and
//              customizable Comms Quick-Reply presets.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace HUDnopy.Models;

/// <summary>
/// Configurable quick-reply message sent to an in-game Elite Dangerous chat channel via touch button or voice.
/// </summary>
public sealed record CommsQuickReplyPreset(
    string Id,
    string Label,
    string Channel,
    string Message,
    string VoiceTrigger)
{
    public static List<CommsQuickReplyPreset> CreateDefaults() =>
    [
        new("o7", "o7 Salute", "/l", "o7 CMDR! Fly safe!", "salute"),
        new("mailslot-in", "Mail Slot (In)", "/l", "Large ship entering mail slot, please clear center!", "entering mailslot"),
        new("mailslot-out", "Mail Slot (Out)", "/l", "Large ship exiting mail slot, coming through!", "exiting mailslot"),
        new("wing-ready", "Wing Ready", "/w", "Systems nominal, ready to jump o7", "wing ready"),
        new("squad-o7", "Squadron o7", "/s", "o7 Squadron! Online and ready.", "squadron salute"),
        new("friendly-rp", "Friendly Explorer", "/l", "Friendly explorer passing through. Safe travels CMDR! o7", "friendly explorer")
    ];
}

/// <summary>
/// Player ReceiveText message captured from the Journal, optionally translated into the HUD language.
/// </summary>
public sealed record CommsChatMessage(
    string Id,
    DateTimeOffset TimestampUtc,
    string TimestampDisplay,
    string Channel,
    string Sender,
    string OriginalText,
    string TranslatedText,
    bool WasTranslated,
    string TargetLanguage);

/// <summary>
/// Live snapshot of the Comms Hub translator feed and configured quick-reply buttons.
/// </summary>
public sealed record CommsHubSnapshot(
    bool TranslatorEnabled,
    bool SpeakTranslations,
    string TargetLanguage,
    int MessageCount,
    int TranslatedCount,
    IReadOnlyList<CommsChatMessage> Messages,
    IReadOnlyList<CommsQuickReplyPreset> QuickReplies)
{
    public static CommsHubSnapshot Empty { get; } = new(
        false,
        false,
        "en-GB",
        0,
        0,
        Array.Empty<CommsChatMessage>(),
        CommsQuickReplyPreset.CreateDefaults());
}
