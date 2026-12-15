// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Infrastructure/StreamerPrivacyService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: 1-click Streamer Privacy mode masking live location, Fleet Carrier,
//              targets, CMDR identity, credits, alerts, and TTS speech at the source.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Masks sensitive commander, location, Fleet Carrier, target, and credit fields at DTO/UI projection
/// time (either globally across Desktop + Web + OBS + TTS, or strictly on the OBS overlay).
/// </summary>
public sealed class StreamerPrivacyService
{
    public const string RedactedTag = "[HIDDEN]";
    public const string MaskedCallsign = "XXX-XXX";
    public const string MaskedCmdr = "CMDR [HIDDEN]";

    private readonly ConfigService _configService;

    /// <summary>Raised outside locks whenever Streamer Privacy settings are toggled or updated.</summary>
    public event Action? PrivacyChanged;

    public StreamerPrivacyService(ConfigService configService)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
    }

    public static string NormalizeScope(string? scope) =>
        string.Equals(scope?.Trim(), "obs-only", StringComparison.OrdinalIgnoreCase)
            ? "obs-only"
            : "global";

    /// <summary>
    /// Captures a thread-safe snapshot of current Streamer Privacy flags.
    /// </summary>
    public (bool Enabled, string Scope, bool HideLocation, bool HideCarrier, bool HideTargetsAndCmdr, bool HideCredits, bool RedactAlertsAndTts) GetSettings()
    {
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            return (
                cfg.StreamerPrivacyEnabled,
                NormalizeScope(cfg.StreamerPrivacyScope),
                cfg.StreamerPrivacyHideLocation,
                cfg.StreamerPrivacyHideCarrier,
                cfg.StreamerPrivacyHideTargetsAndCmdr,
                cfg.StreamerPrivacyHideCredits,
                cfg.StreamerPrivacyRedactAlertsAndTts);
        }
    }

    /// <summary>
    /// Returns true when Streamer Privacy should mask data for the requested <paramref name="surface"/>
    /// (<c>"desktop"</c>, <c>"web"</c>, <c>"obs"</c>, <c>"alert"</c>, or <c>"tts"</c>).
    /// </summary>
    public bool IsActiveForSurface(string surface)
    {
        var (enabled, scope, _, _, _, _, redactAlertsAndTts) = GetSettings();
        if (!enabled)
            return false;

        if (string.Equals(scope, "obs-only", StringComparison.Ordinal))
            return string.Equals(surface, "obs", StringComparison.OrdinalIgnoreCase);

        if (string.Equals(surface, "alert", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(surface, "tts", StringComparison.OrdinalIgnoreCase))
            return redactAlertsAndTts;

        return true;
    }

    /// <summary>
    /// Returns either <paramref name="source"/> unchanged (zero allocation when inactive) or a deep-cloned
    /// <see cref="ShipState"/> snapshot with configured fields masked for <paramref name="surface"/>.
    /// </summary>
    public ShipState CreateSanitizedSnapshot(ShipState source, string surface)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (enabled, scope, hideLocation, hideCarrier, hideTargetsAndCmdr, hideCredits, _) = GetSettings();
        if (!enabled)
            return source;

        if (string.Equals(scope, "obs-only", StringComparison.Ordinal) &&
            !string.Equals(surface, "obs", StringComparison.OrdinalIgnoreCase))
        {
            return source;
        }

        if (!hideLocation && !hideCarrier && !hideTargetsAndCmdr && !hideCredits)
            return source;

        var masked = source.Snapshot();

        if (hideLocation)
        {
            masked.CurrentSystem = RedactedTag;
            masked.BodyName = RedactedTag;
            masked.StationName = RedactedTag;
            masked.ApproachBodyName = string.IsNullOrWhiteSpace(source.ApproachBodyName) ? "" : RedactedTag;
            masked.AssignedLandingStation = string.IsNullOrWhiteSpace(source.AssignedLandingStation) ? "" : RedactedTag;
            masked.DestinationName = string.IsNullOrWhiteSpace(source.DestinationName) ? "" : RedactedTag;
            masked.DestinationSystem = string.IsNullOrWhiteSpace(source.DestinationSystem) ? "" : RedactedTag;
            masked.DestinationBody = string.IsNullOrWhiteSpace(source.DestinationBody) ? "" : RedactedTag;
            masked.JumpTargetSystem = string.IsNullOrWhiteSpace(source.JumpTargetSystem) ? "" : RedactedTag;
            masked.SystemAddress = "";
            masked.CurrentSystemNote = "";
            masked.StarPos = null;
            masked.RawFlags &= ~(uint)EliteStatusFlags.HasLatLong;
            masked.Latitude = 0;
            masked.Longitude = 0;
            masked.Heading = 0;
            masked.EdsmDiscoveryIntel = null;

            if (source.SystemFactions.Count > 0)
                masked.SystemFactions = new List<SystemFactionItem>();

            if (source.NearestDssaCarriers.Count > 0)
                masked.NearestDssaCarriers = new List<DssaCarrierItem>();

            if (source.Market is not null &&
                (!string.IsNullOrWhiteSpace(source.Market.StationName) || !string.IsNullOrWhiteSpace(source.Market.StarSystem)))
            {
                var marketCopy = source.Market.Snapshot();
                if (!string.IsNullOrWhiteSpace(marketCopy.StationName))
                    marketCopy.StationName = RedactedTag;
                if (!string.IsNullOrWhiteSpace(marketCopy.StarSystem))
                    marketCopy.StarSystem = RedactedTag;
                masked.Market = marketCopy;
            }

            if (source.Outfitting is not null &&
                (!string.IsNullOrWhiteSpace(source.Outfitting.StationName) || !string.IsNullOrWhiteSpace(source.Outfitting.StarSystem)))
            {
                var outfittingCopy = source.Outfitting.Snapshot();
                if (!string.IsNullOrWhiteSpace(outfittingCopy.StationName))
                    outfittingCopy.StationName = RedactedTag;
                if (!string.IsNullOrWhiteSpace(outfittingCopy.StarSystem))
                    outfittingCopy.StarSystem = RedactedTag;
                masked.Outfitting = outfittingCopy;
            }

            if (source.Shipyard is not null &&
                (!string.IsNullOrWhiteSpace(source.Shipyard.StationName) || !string.IsNullOrWhiteSpace(source.Shipyard.StarSystem)))
            {
                var shipyardCopy = source.Shipyard.Snapshot();
                if (!string.IsNullOrWhiteSpace(shipyardCopy.StationName))
                    shipyardCopy.StationName = RedactedTag;
                if (!string.IsNullOrWhiteSpace(shipyardCopy.StarSystem))
                    shipyardCopy.StarSystem = RedactedTag;
                masked.Shipyard = shipyardCopy;
            }

            if (source.ActiveMissions.Count > 0)
            {
                var hiddenMissions = new List<MissionItem>(source.ActiveMissions.Count);
                foreach (var mission in source.ActiveMissions)
                {
                    var mCopy = mission.Snapshot();
                    if (!string.IsNullOrWhiteSpace(mCopy.DestinationSystem))
                        mCopy.DestinationSystem = RedactedTag;
                    if (!string.IsNullOrWhiteSpace(mCopy.DestinationStation))
                        mCopy.DestinationStation = RedactedTag;
                    hiddenMissions.Add(mCopy);
                }
                masked.ActiveMissions = hiddenMissions;
            }

            if (source.NavRoute.Count > 0)
            {
                var hiddenRoute = new List<RouteWaypoint>(source.NavRoute.Count);
                for (int i = 0; i < source.NavRoute.Count; i++)
                {
                    var copy = source.NavRoute[i].Snapshot();
                    copy.StarSystem = $"Waypoint #{i + 1} {RedactedTag}";
                    copy.X = null;
                    copy.Y = null;
                    copy.Z = null;
                    hiddenRoute.Add(copy);
                }
                masked.NavRoute = hiddenRoute;
            }

            if (source.RecentVisitedSystems.Count > 0)
                masked.RecentVisitedSystems = new List<VisitedSystemPoint>();

            if (source.ExplorationBodies.Count > 0)
            {
                var hiddenBodies = new List<ExplorationBodyItem>(source.ExplorationBodies.Count);
                for (int i = 0; i < source.ExplorationBodies.Count; i++)
                {
                    var bCopy = source.ExplorationBodies[i].Snapshot();
                    bCopy.BodyName = $"Body #{i + 1} {RedactedTag}";
                    hiddenBodies.Add(bCopy);
                }
                masked.ExplorationBodies = hiddenBodies;
            }

            if (source.PassengerManifest.Count > 0)
            {
                var hiddenPax = new List<PassengerItem>(source.PassengerManifest.Count);
                foreach (var pax in source.PassengerManifest)
                {
                    var pCopy = pax.Snapshot();
                    if (!string.IsNullOrWhiteSpace(pCopy.DestinationSystem))
                        pCopy.DestinationSystem = RedactedTag;
                    if (!string.IsNullOrWhiteSpace(pCopy.DestinationStation))
                        pCopy.DestinationStation = RedactedTag;
                    hiddenPax.Add(pCopy);
                }
                masked.PassengerManifest = hiddenPax;
            }
        }

        if ((hideLocation || hideCarrier) && source.StoredModules.Count > 0)
        {
            string? ownCallsign = source.Carrier?.Callsign?.Trim();
            var hiddenModules = new List<StoredModuleItem>(source.StoredModules.Count);
            foreach (var mod in source.StoredModules)
            {
                var mCopy = mod.Snapshot();
                if (hideLocation && !string.IsNullOrWhiteSpace(mCopy.StarSystem))
                    mCopy.StarSystem = RedactedTag;

                bool isCarrierStation = LooksLikeCarrierCallsign(mCopy.StationName) ||
                    (!string.IsNullOrWhiteSpace(ownCallsign) &&
                     mCopy.StationName.Contains(ownCallsign, StringComparison.OrdinalIgnoreCase));
                if ((hideLocation || (hideCarrier && isCarrierStation)) &&
                    !string.IsNullOrWhiteSpace(mCopy.StationName))
                {
                    mCopy.StationName = RedactedTag;
                }
                hiddenModules.Add(mCopy);
            }
            masked.StoredModules = hiddenModules;
        }

        if ((hideLocation || hideCarrier) && source.StoredShips.Count > 0)
        {
            string? ownCallsign = source.Carrier?.Callsign?.Trim();
            var hiddenShips = new List<StoredShipItem>(source.StoredShips.Count);
            foreach (var ship in source.StoredShips)
            {
                var sCopy = ship.Snapshot();
                if (hideLocation && !string.IsNullOrWhiteSpace(sCopy.StarSystem))
                    sCopy.StarSystem = RedactedTag;

                bool isCarrierStation = LooksLikeCarrierCallsign(sCopy.StationName) ||
                    (!string.IsNullOrWhiteSpace(ownCallsign) &&
                     sCopy.StationName.Contains(ownCallsign, StringComparison.OrdinalIgnoreCase));
                if ((hideLocation || (hideCarrier && isCarrierStation)) &&
                    !string.IsNullOrWhiteSpace(sCopy.StationName))
                {
                    sCopy.StationName = RedactedTag;
                }
                hiddenShips.Add(sCopy);
            }
            masked.StoredShips = hiddenShips;
        }

        if ((hideLocation || hideCarrier) && !string.IsNullOrWhiteSpace(source.CarrierMaterialsStation))
        {
            masked.CarrierMaterialsStation = RedactedTag;
        }

        if (hideCarrier && source.Carrier is not null)
        {
            var carrier = source.Carrier.Snapshot();
            carrier.Name = RedactedTag;
            carrier.Callsign = MaskedCallsign;
            if (!string.IsNullOrWhiteSpace(carrier.System))
                carrier.System = RedactedTag;
            if (!string.IsNullOrWhiteSpace(carrier.Body))
                carrier.Body = RedactedTag;
            if (!string.IsNullOrWhiteSpace(carrier.Destination))
                carrier.Destination = RedactedTag;
            if (!string.IsNullOrWhiteSpace(carrier.DestinationBody))
                carrier.DestinationBody = RedactedTag;
            masked.Carrier = carrier;
        }

        if (hideTargetsAndCmdr)
        {
            masked.CommanderName = MaskedCmdr;
            masked.CommanderFid = "";
            masked.InaraProfile = null;
            if (!string.IsNullOrWhiteSpace(source.ShipIdent) && source.ShipIdent != "---")
                masked.ShipIdent = "XXX";

            if (source.CurrentTarget is not null)
            {
                var target = source.CurrentTarget.Snapshot();
                if (!string.IsNullOrWhiteSpace(target.PilotName))
                    target.PilotName = RedactedTag;
                if (!string.IsNullOrWhiteSpace(target.Faction))
                    target.Faction = RedactedTag;
                masked.CurrentTarget = target;
            }
        }

        if (hideCredits)
        {
            masked.Credits = 0;
            masked.UnsoldCartographyCredits = 0;
            masked.UnsoldExobiologyCredits = 0;
            masked.ShipRebuyCost = 0;
            masked.CargoValueAtRiskCredits = 0;
            var stats = source.SessionStats.Snapshot();
            stats.NetCredits = 0;
            stats.CreditsPerHour = 0;
            masked.SessionStats = stats;

            if (masked.Carrier is not null)
            {
                var carrier = ReferenceEquals(masked.Carrier, source.Carrier)
                    ? source.Carrier.Snapshot()
                    : masked.Carrier;
                carrier.Balance = 0;
                carrier.Reserve = 0;
                carrier.Available = 0;
                carrier.WeeklyUpkeep = 0;
                masked.Carrier = carrier;
            }
        }

        if (source.RecentEvents.Count > 0)
        {
            var hiddenEvents = new List<JournalEntryItem>(source.RecentEvents.Count);
            foreach (var ev in source.RecentEvents)
            {
                var evCopy = ev.Snapshot();
                if (!string.IsNullOrWhiteSpace(evCopy.Summary))
                    evCopy.Summary = RedactFreeText(evCopy.Summary, source, surface);

                if (evCopy.SummaryArguments is { Length: > 0 } rawArgs)
                {
                    var argsCopy = new object?[rawArgs.Length];
                    for (int i = 0; i < rawArgs.Length; i++)
                    {
                        argsCopy[i] = rawArgs[i] is string strArg
                            ? RedactFreeText(strArg, source, surface)
                            : rawArgs[i];
                    }
                    evCopy.SummaryArguments = argsCopy;
                }
                hiddenEvents.Add(evCopy);
            }
            masked.RecentEvents = hiddenEvents;
        }

        return masked;
    }

    /// <summary>
    /// Redacts active system, station, body, commander, and fleet carrier strings inside free-form
    /// alert or speech text when Streamer Privacy is active for <paramref name="surface"/>.
    /// </summary>
    public string RedactFreeText(string? text, ShipState? rawState, string surface)
    {
        if (string.IsNullOrWhiteSpace(text) || rawState is null)
            return text ?? "";

        var (enabled, scope, hideLocation, hideCarrier, hideTargetsAndCmdr, _, redactAlertsAndTts) = GetSettings();
        if (!enabled)
            return text;

        if (string.Equals(scope, "obs-only", StringComparison.Ordinal))
        {
            if (!string.Equals(surface, "obs", StringComparison.OrdinalIgnoreCase))
                return text;
        }
        else if ((string.Equals(surface, "alert", StringComparison.OrdinalIgnoreCase) ||
                  string.Equals(surface, "tts", StringComparison.OrdinalIgnoreCase)) &&
                 !redactAlertsAndTts)
        {
            return text;
        }

        string replacement = string.Equals(surface, "tts", StringComparison.OrdinalIgnoreCase)
            ? "redacted"
            : RedactedTag;

        var tokens = new List<string>(16);
        static void AddToken(List<string> list, string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return;
            string trimmed = raw.Trim();
            if (trimmed.Length < 3 || trimmed is "---" or "[HIDDEN]" or "SIN SEÑAL" or "CMDR DESCONOCIDO")
                return;
            if (!list.Contains(trimmed, StringComparer.OrdinalIgnoreCase))
                list.Add(trimmed);
        }

        static void AddPersonToken(List<string> list, string? raw)
        {
            AddToken(list, raw);
            string trimmed = (raw ?? "").Trim();
            if (trimmed.StartsWith("CMDR ", StringComparison.OrdinalIgnoreCase))
                AddToken(list, trimmed[5..]);
        }

        if (hideLocation)
        {
            AddToken(tokens, rawState.BodyName);
            AddToken(tokens, rawState.ApproachBodyName);
            AddToken(tokens, rawState.StationName);
            AddToken(tokens, rawState.CurrentSystem);
            AddToken(tokens, rawState.DestinationSystem);
            AddToken(tokens, rawState.JumpTargetSystem);
        }

        if (hideCarrier && rawState.Carrier is not null)
        {
            AddToken(tokens, rawState.Carrier.Callsign);
            AddToken(tokens, rawState.Carrier.Name);
            AddToken(tokens, rawState.Carrier.Destination);
        }

        if (hideTargetsAndCmdr)
        {
            AddPersonToken(tokens, rawState.CommanderName);
            AddPersonToken(tokens, rawState.CurrentTarget?.PilotName);
        }

        if (tokens.Count == 0)
            return text;

        tokens.Sort(static (a, b) => b.Length.CompareTo(a.Length));
        string output = text;
        foreach (string token in tokens)
            output = ReplaceSensitiveToken(output, token, replacement);

        return output;
    }

    /// <summary>
    /// Toggles Streamer Privacy ON/OFF, saves config cleanly outside locks, and notifies subscribers.
    /// </summary>
    public bool Toggle()
    {
        bool next;
        lock (ConfigService.StateSyncRoot)
        {
            next = !_configService.Current.StreamerPrivacyEnabled;
            _configService.Current.StreamerPrivacyEnabled = next;
        }

        _configService.Save();
        PrivacyChanged?.Invoke();
        return next;
    }

    /// <summary>
    /// Applies updated Streamer Privacy flags, saves config outside locks, and notifies subscribers.
    /// </summary>
    public void SetPrivacy(
        bool? enabled = null,
        string? scope = null,
        bool? hideLocation = null,
        bool? hideCarrier = null,
        bool? hideTargetsAndCmdr = null,
        bool? hideCredits = null,
        bool? redactAlertsAndTts = null)
    {
        lock (ConfigService.StateSyncRoot)
        {
            var cfg = _configService.Current;
            if (enabled.HasValue)
                cfg.StreamerPrivacyEnabled = enabled.Value;
            if (scope is not null)
                cfg.StreamerPrivacyScope = NormalizeScope(scope);
            if (hideLocation.HasValue)
                cfg.StreamerPrivacyHideLocation = hideLocation.Value;
            if (hideCarrier.HasValue)
                cfg.StreamerPrivacyHideCarrier = hideCarrier.Value;
            if (hideTargetsAndCmdr.HasValue)
                cfg.StreamerPrivacyHideTargetsAndCmdr = hideTargetsAndCmdr.Value;
            if (hideCredits.HasValue)
                cfg.StreamerPrivacyHideCredits = hideCredits.Value;
            if (redactAlertsAndTts.HasValue)
                cfg.StreamerPrivacyRedactAlertsAndTts = redactAlertsAndTts.Value;
        }

        _configService.Save();
        PrivacyChanged?.Invoke();
    }

    private static string ReplaceSensitiveToken(string input, string? token, string replacement)
    {
        if (string.IsNullOrWhiteSpace(token))
            return input;
        string trimmed = token.Trim();
        if (trimmed.Length < 3 || trimmed is "---" or "[HIDDEN]" or "SIN SEÑAL" or "CMDR DESCONOCIDO")
            return input;

        if (trimmed.Length > 4)
        {
            return input.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
                ? input.Replace(trimmed, replacement, StringComparison.OrdinalIgnoreCase)
                : input;
        }

        int searchStart = 0;
        int idx = input.IndexOf(trimmed, searchStart, StringComparison.OrdinalIgnoreCase);
        if (idx < 0)
            return input;

        System.Text.StringBuilder? sb = null;
        int copiedUntil = 0;
        while (idx >= 0)
        {
            bool startOk = idx == 0 || !char.IsLetterOrDigit(input[idx - 1]);
            int afterIdx = idx + trimmed.Length;
            bool endOk = afterIdx >= input.Length || !char.IsLetterOrDigit(input[afterIdx]);
            if (startOk && endOk)
            {
                sb ??= new System.Text.StringBuilder(input.Length + 16);
                sb.Append(input, copiedUntil, idx - copiedUntil);
                sb.Append(replacement);
                copiedUntil = afterIdx;
                searchStart = afterIdx;
            }
            else
            {
                searchStart = idx + 1;
            }

            if (searchStart >= input.Length)
                break;
            idx = input.IndexOf(trimmed, searchStart, StringComparison.OrdinalIgnoreCase);
        }

        if (sb is null)
            return input;

        sb.Append(input, copiedUntil, input.Length - copiedUntil);
        return sb.ToString();
    }

    private static bool LooksLikeCarrierCallsign(string? stationName)
    {
        if (string.IsNullOrWhiteSpace(stationName))
            return false;
        ReadOnlySpan<char> span = stationName.AsSpan().Trim();
        if (span.Length != 7 || span[3] != '-')
            return false;
        for (int i = 0; i < 7; i++)
        {
            if (i == 3)
                continue;
            if (!char.IsAsciiLetterOrDigit(span[i]))
                return false;
        }
        return true;
    }
}
