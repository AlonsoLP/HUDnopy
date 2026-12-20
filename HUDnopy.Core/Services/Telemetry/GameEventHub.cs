// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/Telemetry/GameEventHub.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: In-process pub/sub event bus decoupling Journal ingestion from consumers.
// -----------------------------------------------------------------------------

using System;
using System.Diagnostics;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// In-process pub/sub event bus decoupling Journal ingestion from consumers.
/// </summary>
public sealed class GameEventHub : IGameEventSource
{
    public event Action<GameJournalEvent>? JournalEventReceived;

    public void Publish(GameJournalEvent gameEvent)
    {
        if (!gameEvent.IsHistorical && !gameEvent.IsReplay && gameEvent.EventType is "LoadGame" or "FSDJump" or "Docked" or "Undocked" or "CarrierJump")
            AppDiagnosticsLogger.RecordBreadcrumb("Journal", gameEvent.EventType);

        foreach (var handler in Delegate.EnumerateInvocationList(JournalEventReceived))
        {
            try
            {
                handler(gameEvent);
            }
            catch (Exception ex)
            {
                Trace.TraceError($"Game event subscriber failed: {ex}");
                AppDiagnosticsLogger.Error("GameEventHub", $"Subscriber failed on event '{gameEvent.EventType}'.", ex);
            }
        }
    }
}
