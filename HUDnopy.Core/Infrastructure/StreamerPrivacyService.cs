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
/// Immutable snapshot of Streamer Privacy settings captured under <see cref="ConfigService.StateSyncRoot"/>.
/// </summary>
public readonly record struct StreamerPrivacySettings(
    bool Enabled,
    string Scope,
    bool HideLocation,
    bool HideCarrier,
    bool HideTargetsAndCmdr,
    bool HideCredits,
    bool RedactAlertsAndTts);

/// <summary>
/// Masks sensitive commander, location, Fleet Carrier, target, and credit fields at DTO/UI projection
/// time (either globally across Desktop + Web + OBS + TTS, or strictly on the OBS overlay).
/// </summary>
public sealed class StreamerPrivacyService
{
    public const string RedactedTag = "[HIDDEN]";
    public const string MaskedCallsign = "XXX-XXX";
    public const string MaskedCmdr = "CMDR [HIDDEN]";

    private sealed record SanitizedCacheEntry(ShipState Source, StreamerPrivacySettings Settings, ShipState Masked);
    private sealed record TokenCacheEntry(
        ShipState Source,
        bool HideLocation,
        bool HideCarrier,
        bool HideTargetsAndCmdr,
        string[] Tokens);

    private static readonly Lock TokenCacheLock = new();
    private static TokenCacheEntry? _cachedTokens;

    private readonly ConfigService _configService;
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, SanitizedCacheEntry> _sanitizedCache = new(StringComparer.OrdinalIgnoreCase);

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
    /// Captures a thread-safe <see cref="StreamerPrivacySettings"/> snapshot with a single lock acquisition.
    /// </summary>
    public StreamerPrivacySettings GetSettingsSnapshot()
    {
        lock (ConfigService.StateSyncRoot)
            return CaptureSettings(_configService.Current);
    }

    /// <summary>
    /// Captures a thread-safe snapshot of current Streamer Privacy flags.
    /// </summary>
    public (bool Enabled, string Scope, bool HideLocation, bool HideCarrier, bool HideTargetsAndCmdr, bool HideCredits, bool RedactAlertsAndTts) GetSettings()
    {
        var s = GetSettingsSnapshot();
        return (s.Enabled, s.Scope, s.HideLocation, s.HideCarrier, s.HideTargetsAndCmdr, s.HideCredits, s.RedactAlertsAndTts);
    }

    /// <summary>
    /// Captures an immutable settings snapshot from <paramref name="cfg"/> (call under <see cref="ConfigService.StateSyncRoot"/>).
    /// </summary>
    public static StreamerPrivacySettings CaptureSettings(AppConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        return new StreamerPrivacySettings(
            cfg.StreamerPrivacyEnabled,
            NormalizeScope(cfg.StreamerPrivacyScope),
            cfg.StreamerPrivacyHideLocation,
            cfg.StreamerPrivacyHideCarrier,
            cfg.StreamerPrivacyHideTargetsAndCmdr,
            cfg.StreamerPrivacyHideCredits,
            cfg.StreamerPrivacyRedactAlertsAndTts);
    }

    /// <summary>
    /// Returns true when the provided <paramref name="settings"/> require redaction for <paramref name="surface"/>.
    /// </summary>
    public static bool ShouldRedact(StreamerPrivacySettings settings, string surface)
    {
        if (!settings.Enabled)
            return false;

        if (string.Equals(settings.Scope, "obs-only", StringComparison.Ordinal))
            return string.Equals(surface, "obs", StringComparison.OrdinalIgnoreCase);

        if (string.Equals(surface, "alert", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(surface, "tts", StringComparison.OrdinalIgnoreCase))
            return settings.RedactAlertsAndTts;

        return true;
    }

    /// <summary>
    /// Returns true when Streamer Privacy should mask data for the requested <paramref name="surface"/>
    /// (<c>"desktop"</c>, <c>"web"</c>, <c>"obs"</c>, <c>"alert"</c>, or <c>"tts"</c>).
    /// </summary>
    public bool IsActiveForSurface(string surface) =>
        ShouldRedact(GetSettingsSnapshot(), surface);

    /// <summary>
    /// Returns either <paramref name="source"/> unchanged (zero allocation when inactive) or a cached
    /// deep-cloned <see cref="ShipState"/> snapshot with configured fields masked for <paramref name="surface"/>.
    /// </summary>
    public ShipState CreateSanitizedSnapshot(ShipState source, string surface)
    {
        ArgumentNullException.ThrowIfNull(source);
        return CreateSanitizedSnapshot(source, GetSettingsSnapshot(), surface);
    }

    /// <summary>
    /// Returns either <paramref name="source"/> unchanged (zero allocation when inactive) or a cached
    /// deep-cloned <see cref="ShipState"/> snapshot masked using pre-captured <paramref name="settings"/>.
    /// </summary>
    public ShipState CreateSanitizedSnapshot(ShipState source, StreamerPrivacySettings settings, string surface)
    {
        ArgumentNullException.ThrowIfNull(source);

        bool hideLocation = settings.HideLocation;
        bool hideCarrier = settings.HideCarrier;
        bool hideTargetsAndCmdr = settings.HideTargetsAndCmdr;
        bool hideCredits = settings.HideCredits;

        if (!ShouldRedact(settings, surface))
            return source;

        if (!hideLocation && !hideCarrier && !hideTargetsAndCmdr && !hideCredits)
            return source;

        string cacheKey = string.Equals(surface, "tts", StringComparison.OrdinalIgnoreCase) ? "tts" : "visual";
        lock (_cacheLock)
        {
            if (_sanitizedCache.TryGetValue(cacheKey, out var cached) &&
                ReferenceEquals(cached.Source, source) &&
                cached.Settings == settings)
            {
                return cached.Masked;
            }
        }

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
            masked.LandedShipLatitude = null;
            masked.LandedShipLongitude = null;
            masked.LandedShipBodyName = string.IsNullOrWhiteSpace(source.LandedShipBodyName) ? "" : RedactedTag;
            masked.EdsmDiscoveryIntel = null;

            if (source.SystemFactions.Count > 0)
                masked.SystemFactions = new List<SystemFactionItem>();

            if (source.WatchedBgsFactions.Count > 0)
                masked.WatchedBgsFactions = new List<EliteBgsFactionWatchItem>();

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
                    bCopy.SystemName = RedactedTag;
                    bCopy.BodyName = $"Body #{i + 1} {RedactedTag}";
                    if (bCopy.Stations.Count > 0)
                        bCopy.Stations = new List<string>();
                    if (bCopy.Rings.Count > 0)
                    {
                        for (int rIdx = 0; rIdx < bCopy.Rings.Count; rIdx++)
                        {
                            bCopy.Rings[rIdx].Name = $"Ring #{rIdx + 1} {RedactedTag}";
                        }
                    }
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

            if (source.ExobiologyTracker is not null)
            {
                var exo = source.ExobiologyTracker.Snapshot();
                if (!string.IsNullOrWhiteSpace(exo.BodyName))
                    exo.BodyName = RedactedTag;
                exo.LastSampleLatitude = null;
                exo.LastSampleLongitude = null;
                exo.SamplePoints = new List<ExoSamplePoint>();
                masked.ExobiologyTracker = exo;
            }

            if (source.RecentSurfaceEvents.Count > 0)
                masked.RecentSurfaceEvents = new List<SurfaceEventItem>();

            if (source.ArdentMarketOffers.Count > 0)
                masked.ArdentMarketOffers = new List<ArdentMarketOfferItem>();

            if (!string.IsNullOrWhiteSpace(source.Colonisation.ProjectName) ||
                !string.IsNullOrWhiteSpace(source.Colonisation.RavenBuildId) ||
                source.Colonisation.MarketId.HasValue)
            {
                var col = source.Colonisation.Snapshot();
                col.MarketId = null;
                col.RavenBuildId = "";
                if (!string.IsNullOrWhiteSpace(col.ProjectName))
                    col.ProjectName = RedactedTag;
                masked.Colonisation = col;
            }

            if (source.MassacreStacks.Count > 0)
            {
                var stacks = new List<MassacreStackItem>(source.MassacreStacks.Count);
                foreach (var st in source.MassacreStacks)
                {
                    var copy = st.Snapshot();
                    if (!string.IsNullOrWhiteSpace(copy.IssuingFaction))
                        copy.IssuingFaction = RedactedTag;
                    if (!string.IsNullOrWhiteSpace(copy.TargetFaction))
                        copy.TargetFaction = RedactedTag;
                    stacks.Add(copy);
                }
                masked.MassacreStacks = stacks;
            }

            if (source.CombatSession.ByFaction.Count > 0)
            {
                var combat = source.CombatSession.Snapshot();
                foreach (var f in combat.ByFaction)
                {
                    if (!string.IsNullOrWhiteSpace(f.Faction))
                        f.Faction = RedactedTag;
                }
                masked.CombatSession = combat;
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

        if (hideCarrier)
        {
            string? ownCallsign = source.Carrier?.Callsign?.Trim();
            string? ownCarrierName = source.Carrier?.Name?.Trim();
            bool IsCarrierText(string? value) =>
                !string.IsNullOrWhiteSpace(value) &&
                (LooksLikeCarrierCallsign(value) ||
                 (!string.IsNullOrWhiteSpace(ownCallsign) &&
                  value.Contains(ownCallsign, StringComparison.OrdinalIgnoreCase)) ||
                 (!string.IsNullOrWhiteSpace(ownCarrierName) &&
                  ownCarrierName.Length >= 3 &&
                  value.Contains(ownCarrierName, StringComparison.OrdinalIgnoreCase)));

            if (!hideLocation)
            {
                if (IsCarrierText(source.StationName))
                    masked.StationName = MaskedCallsign;
                if (IsCarrierText(source.AssignedLandingStation))
                    masked.AssignedLandingStation = MaskedCallsign;
                if (IsCarrierText(source.DestinationName))
                    masked.DestinationName = MaskedCallsign;

                if (source.Market is not null && IsCarrierText(source.Market.StationName))
                {
                    var marketCopy = source.Market.Snapshot();
                    marketCopy.StationName = MaskedCallsign;
                    masked.Market = marketCopy;
                }
                if (source.Outfitting is not null && IsCarrierText(source.Outfitting.StationName))
                {
                    var outfittingCopy = source.Outfitting.Snapshot();
                    outfittingCopy.StationName = MaskedCallsign;
                    masked.Outfitting = outfittingCopy;
                }
                if (source.Shipyard is not null && IsCarrierText(source.Shipyard.StationName))
                {
                    var shipyardCopy = source.Shipyard.Snapshot();
                    shipyardCopy.StationName = MaskedCallsign;
                    masked.Shipyard = shipyardCopy;
                }
            }

            if (source.CarrierCargo.Count > 0)
                masked.CarrierCargo = new List<CarrierCargoItem>();
            if (source.CarrierMarketOrders.Count > 0)
                masked.CarrierMarketOrders = new List<CarrierMarketOrderItem>();
            if (source.CarrierMaterials.Count > 0)
                masked.CarrierMaterials = new List<CarrierMaterialItem>();
        }
        else
        {
            if (hideLocation && source.CarrierCargo.Count > 0)
            {
                var hiddenCargo = new List<CarrierCargoItem>(source.CarrierCargo.Count);
                foreach (var item in source.CarrierCargo)
                {
                    var copy = item.Snapshot();
                    if (!string.IsNullOrWhiteSpace(copy.OriginSystem))
                        copy.OriginSystem = RedactedTag;
                    hiddenCargo.Add(copy);
                }
                masked.CarrierCargo = hiddenCargo;
            }
            if (hideCredits && source.CarrierMarketOrders.Count > 0)
            {
                var hiddenOrders = new List<CarrierMarketOrderItem>(source.CarrierMarketOrders.Count);
                foreach (var order in source.CarrierMarketOrders)
                {
                    var copy = order.Snapshot();
                    copy.Price = 0;
                    hiddenOrders.Add(copy);
                }
                masked.CarrierMarketOrders = hiddenOrders;
            }
        }

        if ((hideCarrier || hideLocation) && source.Carrier is not null)
        {
            var carrier = source.Carrier.Snapshot();
            if (hideCarrier)
            {
                carrier.Name = RedactedTag;
                carrier.Callsign = MaskedCallsign;
            }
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
                target.WatchlistTag = "";
                target.WatchlistNotes = "";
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
            stats.StartCredits = null;
            stats.NetCredits = 0;
            stats.CreditsPerHour = 0;
            masked.SessionStats = stats;

            if (masked.ActiveMissions.Count > 0)
            {
                var missions = ReferenceEquals(masked.ActiveMissions, source.ActiveMissions)
                    ? source.ActiveMissions.ConvertAll(static m => m.Snapshot())
                    : masked.ActiveMissions;
                foreach (var m in missions)
                    m.Reward = null;
                masked.ActiveMissions = missions;
            }

            if (masked.StoredShips.Count > 0)
            {
                var ships = ReferenceEquals(masked.StoredShips, source.StoredShips)
                    ? source.StoredShips.ConvertAll(static s => s.Snapshot())
                    : masked.StoredShips;
                foreach (var s in ships)
                    s.Value = 0;
                masked.StoredShips = ships;
            }

            if (masked.StoredModules.Count > 0)
            {
                var modules = ReferenceEquals(masked.StoredModules, source.StoredModules)
                    ? source.StoredModules.ConvertAll(static m => m.Snapshot())
                    : masked.StoredModules;
                foreach (var m in modules)
                {
                    m.BuyPrice = 0;
                    m.TransferCost = 0;
                }
                masked.StoredModules = modules;
            }

            if (masked.ExplorationBodies.Count > 0)
            {
                var bodies = ReferenceEquals(masked.ExplorationBodies, source.ExplorationBodies)
                    ? source.ExplorationBodies.ConvertAll(static b => b.Snapshot())
                    : masked.ExplorationBodies;
                foreach (var b in bodies)
                {
                    b.EstimatedCredits = null;
                    b.EstimatedExobiologyCredits = null;
                }
                masked.ExplorationBodies = bodies;
            }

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

            if (masked.CombatSession.PendingCredits != 0 ||
                masked.CombatSession.CreditsPerHour != 0 ||
                masked.CombatSession.ByFaction.Count > 0)
            {
                var combat = ReferenceEquals(masked.CombatSession, source.CombatSession)
                    ? source.CombatSession.Snapshot()
                    : masked.CombatSession;
                combat.PendingCredits = 0;
                combat.CreditsPerHour = 0;
                foreach (var f in combat.ByFaction)
                    f.PendingCredits = 0;
                masked.CombatSession = combat;
            }

            if (masked.MassacreStacks.Count > 0)
            {
                var stacks = ReferenceEquals(masked.MassacreStacks, source.MassacreStacks)
                    ? source.MassacreStacks.ConvertAll(static s => s.Snapshot())
                    : masked.MassacreStacks;
                foreach (var st in stacks)
                    st.TotalReward = 0;
                masked.MassacreStacks = stacks;
            }

            if (masked.CurrentTarget is not null && masked.CurrentTarget.Bounty != 0)
            {
                var target = ReferenceEquals(masked.CurrentTarget, source.CurrentTarget)
                    ? source.CurrentTarget.Snapshot()
                    : masked.CurrentTarget;
                target.Bounty = 0;
                masked.CurrentTarget = target;
            }
        }

        if (source.RecentEvents.Count > 0)
        {
            var prebuiltTokens = BuildRedactionTokens(source, settings);
            string replacement = string.Equals(surface, "tts", StringComparison.OrdinalIgnoreCase)
                ? "redacted"
                : RedactedTag;
            var hiddenEvents = new List<JournalEntryItem>(source.RecentEvents.Count);
            foreach (var ev in source.RecentEvents)
            {
                var evCopy = ev.Snapshot();
                if (!string.IsNullOrWhiteSpace(evCopy.Summary))
                    evCopy.Summary = ApplyRedactionTokens(evCopy.Summary, prebuiltTokens, replacement);

                if (evCopy.SummaryArguments is { Length: > 0 } rawArgs)
                {
                    var argsCopy = new object?[rawArgs.Length];
                    for (int i = 0; i < rawArgs.Length; i++)
                    {
                        argsCopy[i] = rawArgs[i] is string strArg
                            ? ApplyRedactionTokens(strArg, prebuiltTokens, replacement)
                            : rawArgs[i];
                    }
                    evCopy.SummaryArguments = argsCopy;
                }
                hiddenEvents.Add(evCopy);
            }
            masked.RecentEvents = hiddenEvents;
        }

        lock (_cacheLock)
            _sanitizedCache[cacheKey] = new SanitizedCacheEntry(source, settings, masked);

        return masked;
    }

    /// <summary>
    /// Redacts active system, station, body, commander, and fleet carrier strings inside free-form
    /// alert or speech text when Streamer Privacy is active for <paramref name="surface"/>.
    /// </summary>
    public string RedactFreeText(string? text, ShipState? rawState, string surface) =>
        RedactFreeText(text, rawState, GetSettingsSnapshot(), surface);

    /// <summary>
    /// Redacts active system, station, body, commander, and fleet carrier strings inside free-form
    /// text using a pre-captured <see cref="StreamerPrivacySettings"/> snapshot.
    /// </summary>
    public static string RedactFreeText(string? text, ShipState? rawState, StreamerPrivacySettings settings, string surface = "web")
    {
        if (string.IsNullOrWhiteSpace(text) || rawState is null)
            return text ?? "";

        if (!ShouldRedact(settings, surface))
            return text;

        string replacement = string.Equals(surface, "tts", StringComparison.OrdinalIgnoreCase)
            ? "redacted"
            : RedactedTag;

        var tokens = BuildRedactionTokens(rawState, settings);
        return ApplyRedactionTokens(text, tokens, replacement);
    }

    private static string[] BuildRedactionTokens(ShipState rawState, StreamerPrivacySettings settings)
    {
        bool hideLocation = settings.HideLocation;
        bool hideCarrier = settings.HideCarrier;
        bool hideTargetsAndCmdr = settings.HideTargetsAndCmdr;

        if (!hideLocation && !hideCarrier && !hideTargetsAndCmdr)
            return Array.Empty<string>();

        lock (TokenCacheLock)
        {
            if (_cachedTokens is { } cached &&
                ReferenceEquals(cached.Source, rawState) &&
                cached.HideLocation == hideLocation &&
                cached.HideCarrier == hideCarrier &&
                cached.HideTargetsAndCmdr == hideTargetsAndCmdr)
            {
                return cached.Tokens;
            }
        }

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
            AddToken(tokens, rawState.LandedShipBodyName);
            AddToken(tokens, rawState.ApproachBodyName);
            AddToken(tokens, rawState.StationName);
            AddToken(tokens, rawState.AssignedLandingStation);
            AddToken(tokens, rawState.CurrentSystem);
            AddToken(tokens, rawState.DestinationSystem);
            AddToken(tokens, rawState.DestinationName);
            AddToken(tokens, rawState.DestinationBody);
            AddToken(tokens, rawState.JumpTargetSystem);
            if (rawState.Carrier is not null)
            {
                AddToken(tokens, rawState.Carrier.System);
                AddToken(tokens, rawState.Carrier.Body);
            }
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

        if (tokens.Count > 1)
            tokens.Sort(static (a, b) => b.Length.CompareTo(a.Length));
        string[] result = tokens.Count == 0 ? Array.Empty<string>() : tokens.ToArray();
        lock (TokenCacheLock)
            _cachedTokens = new TokenCacheEntry(rawState, hideLocation, hideCarrier, hideTargetsAndCmdr, result);
        return result;
    }

    private static string ApplyRedactionTokens(string text, string[] tokens, string replacement)
    {
        if (tokens.Length == 0)
            return text;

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
        RaisePrivacyChanged();
        return next;
    }

    private void RaisePrivacyChanged()
    {
        foreach (var h in Delegate.EnumerateInvocationList(PrivacyChanged))
        {
            try { h(); }
            catch (Exception ex) { AppDiagnosticsLogger.Error("StreamerPrivacy", "PrivacyChanged subscriber failed.", ex); }
        }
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
        RaisePrivacyChanged();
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

    /// <summary>
    /// Redacts ship-name and free-text details in <see cref="ShipIntegritySnapshot"/> when <paramref name="hideTargetsAndCmdr"/> is active.
    /// </summary>
    public static ShipIntegritySnapshot MaskShipIntegrity(
        ShipIntegritySnapshot snap,
        ShipState rawState,
        StreamerPrivacySettings privacy,
        bool hideTargetsAndCmdr,
        string surface)
    {
        if (!hideTargetsAndCmdr)
            return snap;
        string safeLabel = string.IsNullOrWhiteSpace(snap.ShipLabel) ? "" : RedactedTag;
        string safeSummary = RedactFreeText(snap.StatusSummary ?? "", rawState, privacy, surface);
        string safeGuard = RedactFreeText(snap.PaintGuardMessage ?? "", rawState, privacy, surface);
        if (!string.IsNullOrWhiteSpace(snap.ShipLabel))
        {
            safeSummary = safeSummary.Replace(snap.ShipLabel, RedactedTag, StringComparison.OrdinalIgnoreCase);
            safeGuard = safeGuard.Replace(snap.ShipLabel, RedactedTag, StringComparison.OrdinalIgnoreCase);
        }
        return snap with
        {
            ShipLabel = safeLabel,
            StatusSummary = safeSummary,
            PaintGuardMessage = safeGuard
        };
    }

    /// <summary>
    /// Redacts the rebuy balance checklist detail when <paramref name="hideCredits"/> is active.
    /// </summary>
    public static FlightChecklistSnapshot MaskFlightChecklist(FlightChecklistSnapshot snap, bool hideCredits)
    {
        if (!hideCredits || snap.Items.Count == 0)
            return snap;

        bool changed = false;
        var items = new List<FlightChecklistItemSnapshot>(snap.Items.Count);
        foreach (var item in snap.Items)
        {
            if (string.Equals(item.Id, "rebuy_ok", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(item.StatusDetail) &&
                !string.Equals(item.StatusDetail, "Rebuy pending Loadout", StringComparison.OrdinalIgnoreCase))
            {
                items.Add(item with { StatusDetail = RedactedTag });
                changed = true;
            }
            else
            {
                items.Add(item);
            }
        }
        return changed ? snap with { Items = items } : snap;
    }

    /// <summary>
    /// Redacts active filename and location references in <see cref="FlightRecorderStatus"/> when <paramref name="hideLocation"/> is active.
    /// </summary>
    public static FlightRecorderStatus MaskFlightRecorder(
        FlightRecorderStatus status,
        ShipState rawState,
        StreamerPrivacySettings privacy,
        bool hideLocation,
        string surface)
    {
        if (!hideLocation)
            return status;
        string safeStatus = status.StatusText ?? "";
        if (!string.IsNullOrWhiteSpace(status.ActiveFileName))
            safeStatus = safeStatus.Replace(status.ActiveFileName, RedactedTag, StringComparison.OrdinalIgnoreCase);
        safeStatus = RedactFreeText(safeStatus, rawState, privacy, surface);
        return status with
        {
            ActiveFileName = string.IsNullOrWhiteSpace(status.ActiveFileName) ? "" : RedactedTag,
            StatusText = safeStatus
        };
    }
}
