// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Platform/ExternalServiceHealthItem.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Live health status model and evaluator for opt-in external integrations.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using HUDnopy.Localization;
using HUDnopy.Services;
using HUDnopy.Services.Integrations;

namespace HUDnopy.Models;

/// <summary>
/// Live health snapshot for a single external integration displayed in Desktop and Web LED strips.
/// </summary>
public sealed record ExternalServiceHealthItem(
    string Id,
    string Name,
    bool Enabled,
    string Status,
    string Detail);

/// <summary>
/// Evaluates live connectivity and recent operation status for all opt-in external services
/// without triggering any network requests.
/// </summary>
public static class ExternalServiceHealthEvaluator
{
    public static List<ExternalServiceHealthItem> Build(
        AppConfig cfg,
        ShipState state,
        SpanshSystemDataService? spansh = null,
        CommunitySyncService? communitySync = null,
        FrontierCapiService? frontierCapi = null,
        EliteBgsWatchlistService? eliteBgs = null,
        ArdentMarketService? ardent = null,
        EdastroCanonnService? edastroCanonn = null,
        DiscordIntegrationService? discord = null,
        GalpediaService? galpedia = null,
        string? language = null)
    {
        string rawLang = string.IsNullOrWhiteSpace(language) ? cfg.InterfaceLanguage : language;
        string lang = LanguageCatalog.TryNormalize(rawLang, out var normalizedLang) ? normalizedLang : "en-GB";
        var fl = FlightTranslations.ForLanguage(lang);
        var culture = CultureInfo.GetCultureInfo(lang);
        string T(string key, string fallback) => fl.TryGetValue(key, out var v) ? v : fallback;
        string F(string key, string fallback, params object[] args) => string.Format(culture, T(key, fallback), args);

        string disabled = T("svcHealthDisabled", "Disabled");
        string ready = T("svcHealthReady", "Ready");
        var items = new List<ExternalServiceHealthItem>(10);

        // 1. Frontier cAPI
        if (cfg.EnableFrontierCapi)
        {
            string capiRaw = frontierCapi?.LastStatus ?? "";
            string st = HasError(capiRaw) ? "error"
                : (frontierCapi?.IsConnected == true ? "ok" : "warn");
            string detail = !string.IsNullOrWhiteSpace(capiRaw)
                ? capiRaw
                : (frontierCapi?.IsConnected == true ? T("svcHealthConnected", "Connected") : T("svcHealthAwaitingSignIn", "Awaiting sign-in"));
            items.Add(new("capi", "cAPI", true, st, detail));
        }
        else items.Add(new("capi", "cAPI", false, "off", disabled));

        // 2. EDDN
        if (cfg.EnableEddnUpload)
        {
            string raw = communitySync?.LastEddnStatus ?? "";
            int count = communitySync?.EddnUploadedCount ?? 0;
            string st = HasError(raw) ? "error" : (count > 0 || raw.Contains("OK", StringComparison.OrdinalIgnoreCase) ? "ok" : "warn");
            string detail = count > 0 ? F("svcHealthSentCount", "{0} sent", count)
                : (string.IsNullOrWhiteSpace(raw) ? T("svcHealthWaitingEvents", "Ready (waiting events)") : raw);
            items.Add(new("eddn", "EDDN", true, st, detail));
        }
        else items.Add(new("eddn", "EDDN", false, "off", disabled));

        // 3. EDSM
        if (cfg.EnableEdsmSync)
        {
            string edsmSt = communitySync?.LastEdsmStatus ?? "";
            string syncSt = communitySync?.LastSyncStatus ?? "";
            bool hasIntel = state.EdsmDiscoveryIntel is not null;
            bool edsmError = !string.IsNullOrWhiteSpace(edsmSt)
                ? HasError(edsmSt)
                : (HasError(syncSt) && syncSt.Contains("EDSM", StringComparison.OrdinalIgnoreCase) && !syncSt.Contains("Inara", StringComparison.OrdinalIgnoreCase));
            string st = edsmError ? "error"
                : (hasIntel || edsmSt.Contains("OK", StringComparison.OrdinalIgnoreCase) || syncSt.Contains("EDSM OK", StringComparison.OrdinalIgnoreCase) ? "ok" : "warn");
            string detail = hasIntel ? F("svcHealthBodiesCount", "{0} ({1} bodies)", state.EdsmDiscoveryIntel!.SystemName, state.EdsmDiscoveryIntel.KnownBodiesCount)
                : (string.IsNullOrWhiteSpace(cfg.EdsmApiKey) ? T("svcHealthReadOnlyNoKey", "Read-only (no API key)") : ready);
            items.Add(new("edsm", "EDSM", true, st, detail));
        }
        else items.Add(new("edsm", "EDSM", false, "off", disabled));

        // 4. Inara
        if (cfg.EnableInaraSync)
        {
            string inaraSt = communitySync?.LastInaraStatus ?? "";
            string syncSt = communitySync?.LastSyncStatus ?? "";
            int sent = communitySync?.InaraUploadedCount ?? 0;
            bool hasProfile = state.InaraProfile is not null;
            bool inaraError = !string.IsNullOrWhiteSpace(inaraSt)
                ? HasError(inaraSt)
                : (HasError(syncSt) && syncSt.Contains("Inara", StringComparison.OrdinalIgnoreCase) && !syncSt.Contains("EDSM", StringComparison.OrdinalIgnoreCase));
            string st = inaraError ? "error"
                : (sent > 0 || hasProfile || inaraSt.Contains("OK", StringComparison.OrdinalIgnoreCase) || syncSt.Contains("Inara OK", StringComparison.OrdinalIgnoreCase) ? "ok" : "warn");
            string detail = sent > 0 ? F("svcHealthSentCount", "{0} sent", sent)
                : hasProfile ? $"CMDR {state.InaraProfile!.CommanderName}"
                : (string.IsNullOrWhiteSpace(cfg.InaraApiKey) ? T("svcHealthReadOnlyNoKey", "Read-only (no API key)") : ready);
            items.Add(new("inara", "Inara", true, st, detail));
        }
        else items.Add(new("inara", "Inara", false, "off", disabled));

        // 5. Spansh
        if (cfg.EnableSpanshSystemData)
        {
            var spState = spansh?.State;
            string st = spState?.Status switch
            {
                SpanshSystemDataStatus.Ready => "ok",
                SpanshSystemDataStatus.Error => "error",
                _ => "warn"
            };
            string detail = spState?.Snapshot is { } snap
                ? F("svcHealthBodiesCount", "{0} ({1} bodies)", snap.Name, snap.BodyCount)
                : T("svcHealthWaitingSystem", "Waiting system");
            items.Add(new("spansh", "Spansh", true, st, detail));
        }
        else items.Add(new("spansh", "Spansh", false, "off", disabled));

        // 6. EliteBGS
        if (cfg.EnableEliteBgsWatchlist)
        {
            string raw = eliteBgs?.LastStatus ?? "";
            int cnt = state.WatchedBgsFactions.Count;
            string st = HasError(raw) ? "error" : (cnt > 0 ? "ok" : "warn");
            string detail = cnt > 0 ? F("svcHealthTrackedCount", "{0} tracked", cnt)
                : (string.IsNullOrWhiteSpace(raw) ? T("svcHealthWaitingRefresh", "Waiting refresh") : raw);
            items.Add(new("bgs", "BGS", true, st, detail));
        }
        else items.Add(new("bgs", "BGS", false, "off", disabled));

        // 7. Ardent Market
        if (cfg.EnableArdentMarketApi)
        {
            string raw = ardent?.LastStatus ?? "";
            string st = HasError(raw) ? "error" : (state.ArdentMarketOffers.Count > 0 ? "ok" : "warn");
            string detail = string.IsNullOrWhiteSpace(raw) ? T("svcHealthOnDemandReady", "On-demand ready") : raw;
            items.Add(new("ardent", "Ardent", true, st, detail));
        }
        else items.Add(new("ardent", "Ardent", false, "off", disabled));

        // 8. EDAstro DSSA / Canonn
        if (cfg.EnableEdastroDssa || cfg.EnableCanonnUpload)
        {
            string raw = edastroCanonn?.LastStatus ?? "";
            int dssa = state.NearestDssaCarriers.Count;
            int canonn = edastroCanonn?.CanonnUploadedCount ?? 0;
            string st = HasError(raw) ? "error" : ((dssa > 0 || canonn > 0) ? "ok" : "warn");
            string detail = dssa > 0 ? F("svcHealthDssaCached", "DSSA: {0} cached", dssa)
                : (canonn > 0 ? F("svcHealthCanonnSent", "Canonn: {0} sent", canonn) : (!string.IsNullOrWhiteSpace(raw) ? raw : ready));
            items.Add(new("dssa", "DSSA", true, st, detail));
        }
        else items.Add(new("dssa", "DSSA", false, "off", disabled));

        // 9. Galpedia
        if (cfg.EnableGalpedia)
        {
            var gEntry = galpedia?.CurrentEntry;
            string st = gEntry is { Found: true } ? "ok" : "warn";
            string detail = gEntry is { Found: true }
                ? $"{gEntry.Title} ({gEntry.Source})"
                : T("svcHealthOnDemandReady", "On-demand ready");
            items.Add(new("galpedia", "Galpedia", true, st, detail));
        }
        else items.Add(new("galpedia", "Galpedia", false, "off", disabled));

        // 10. Discord
        if (cfg.EnableDiscord)
        {
            string raw = discord?.LastStatus ?? "";
            bool ipcOk = discord?.IsIpcConnected == true;
            bool hasWebhook = !string.IsNullOrWhiteSpace(cfg.DiscordWebhookUrl);
            string st = HasError(raw) ? "error" : (ipcOk || hasWebhook ? "ok" : "warn");
            string detail = ipcOk ? "Rich Presence OK"
                : (hasWebhook ? T("svcHealthWebhookReady", "Webhook ready")
                : (string.IsNullOrWhiteSpace(raw) ? T("svcHealthWaitingDiscord", "Waiting Discord") : raw));
            items.Add(new("discord", "Discord", true, st, detail));
        }
        else items.Add(new("discord", "Discord", false, "off", disabled));

        return items;
    }

    private static bool HasError(string? text) =>
        !string.IsNullOrWhiteSpace(text) &&
        (text.Contains("error", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("fail", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("HTTP 4", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("HTTP 5", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("expir", StringComparison.OrdinalIgnoreCase) ||
         text.Contains("caducad", StringComparison.OrdinalIgnoreCase));
}
