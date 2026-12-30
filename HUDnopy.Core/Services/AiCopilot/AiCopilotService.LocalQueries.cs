// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/AiCopilot/AiCopilotService.LocalQueries.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Zero-LLM instant cockpit telemetry queries, field note shortcuts,
//              and offline faction/system reports.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using HUDnopy.Localization;
using HUDnopy.Models;
using HUDnopy.Services.AiCopilot;

namespace HUDnopy.Services;

public sealed partial class AiCopilotService
{
    /// <summary>
    /// Answers ultra-frequent single-stat cockpit voice queries in 0 ms / 0 LLM tokens.
    /// </summary>
    private static readonly string[] InstantQueryLeadInPrefixes =
    [
        "por favor ", "dime ", "decime ", "cual es ", "cuanto ", "cuanta ", "cuantos ", "cuantas ",
        "please ", "tell me ", "what is ", "whats ", "how much ", "how many ",
        "dis moi ", "s il te plait ", "quel est ", "quelle est ", "combien de ",
        "sag mir ", "bitte ", "wie ist ", "wie viel ", "wie viele ",
        "скажи ", "пожалуйста ", "сколько ", "какая ", "какой ",
        "me diga ", "diz me ", "qual e "
    ];

    private static readonly string[] InstantQueryCompoundConnectors =
    [
        " y ", " pero ", " porque ", " aunque ", " mientras ",
        " and ", " but ", " why ", " because ", " while ",
        " et ", " mais ", " pourquoi ", " parce que ",
        " und ", " aber ", " warum ", " weil ",
        " и ", " но ", " почему ", " потому ",
        " e ", " mas "
    ];

    private static readonly string[] FactionQueryPrefixes =
    [
        "faccion ", "faction ", "fraktion ", "фракция ", "facao "
    ];

    [GeneratedRegex(@"^\s*(?:save note|pin note|field note|guardar nota|anotar)\s*[:\-]?\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FieldNoteCommandRegex();

    [GeneratedRegex(@"^\s*¿?\s*(?:navigate to|navegar a|gu[ií]ame a|go to coordinates|coordenadas)\s+(-?\d+(?:[.,]\d+)?)\s*[,;\s]\s*(-?\d+(?:[.,]\d+)?)\s*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CoordinateNavRegex();

    [GeneratedRegex(@"^\s*(?:how to farm|where to farm|farm material|donde farmear|como farmear|farmear)\s+(.+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FarmMaterialRegex();

    private static string StripLeadingWakeWordRaw(string rawPrompt, string? wakeWord)
    {
        string trimmed = (rawPrompt ?? "").Trim();
        string wake = (wakeWord ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed) || string.IsNullOrEmpty(wake))
            return trimmed;

        if (trimmed.StartsWith(wake, StringComparison.OrdinalIgnoreCase))
        {
            if (trimmed.Length == wake.Length)
                return "";

            char boundary = trimmed[wake.Length];
            if (!char.IsLetterOrDigit(boundary))
            {
                int idx = wake.Length;
                while (idx < trimmed.Length && (char.IsWhiteSpace(trimmed[idx]) || trimmed[idx] is ',' or ':' or ';' or '-'))
                    idx++;
                return trimmed[idx..];
            }
        }

        return trimmed;
    }

    private static string StripInstantQueryLeadIn(string norm)
    {
        string current = norm;
        for (int pass = 0; pass < 2; pass++)
        {
            bool stripped = false;
            foreach (string prefix in InstantQueryLeadInPrefixes)
            {
                if (current.StartsWith(prefix, StringComparison.Ordinal) && current.Length > prefix.Length + 2)
                {
                    current = current[prefix.Length..].TrimStart();
                    stripped = true;
                    break;
                }
            }
            if (!stripped)
                break;
        }
        return current;
    }

    internal (bool Matched, string Reply) TryAnswerInstantTelemetryQuery(
        AppConfig cfg,
        string rawPrompt,
        string? preNormalizedInput = null)
    {
        string wakeStrippedRaw = StripLeadingWakeWordRaw(rawPrompt, cfg.AiWakeWord);

        // Allow free-form field notes containing connectors or more than 8 words to bypass the LLM.
        if (FieldNotes is not null && !string.IsNullOrWhiteSpace(wakeStrippedRaw))
        {
            var noteMatch = FieldNoteCommandRegex().Match(wakeStrippedRaw);
            if (noteMatch.Success)
            {
                bool hideLocForNote = StreamerPrivacy?.GetSettingsSnapshot() is { } psNote &&
                    StreamerPrivacyService.ShouldRedact(psNote, "desktop") &&
                    psNote.HideLocation;
                var (_, _, msg) = FieldNotes.AddNote(noteMatch.Groups[1].Value, hideSensitiveLocation: hideLocForNote);
                return (true, msg);
            }
        }

        if (rawPrompt.Length > 140 && string.IsNullOrWhiteSpace(preNormalizedInput))
            return (false, "");

        string norm = string.IsNullOrWhiteSpace(preNormalizedInput)
            ? AiTextUtilities.NormalizeVoiceMatchText(rawPrompt, cfg.AiWakeWord)
            : preNormalizedInput;
        if (string.IsNullOrWhiteSpace(norm))
            return (false, "");

        string padded = $" {norm} ";
        foreach (string connector in InstantQueryCompoundConnectors)
        {
            if (padded.Contains(connector, StringComparison.Ordinal))
                return (false, "");
        }

        int wordCount = CountWords(norm);
        if (wordCount > 8)
            return (false, "");

        var s = GetEffectiveStateForCopilot();
        var ops = OperationsTranslations.ForLanguage(cfg.InterfaceLanguage);
        var cult = LanguageCatalog.GetCulture(cfg.InterfaceLanguage);

        // Try matching direct phrase first, then after stripping polite lead-ins (e.g. "dime cuanto combustible").
        string stripped = StripInstantQueryLeadIn(norm);
        return TryMatchInstantQueryCore(cfg, wakeStrippedRaw, norm, s, ops, cult, isSecondPass: false) is { Matched: true } direct
            ? direct
            : (!string.Equals(stripped, norm, StringComparison.Ordinal)
                ? TryMatchInstantQueryCore(cfg, wakeStrippedRaw, stripped, s, ops, cult, isSecondPass: true)
                : (false, ""));
    }

    private (bool Matched, string Reply) TryMatchInstantQueryCore(
        AppConfig cfg,
        string rawPrompt,
        string norm,
        ShipState s,
        IReadOnlyDictionary<string, string> ops,
        CultureInfo cult,
        bool isSecondPass)
    {
        var privacySettings = StreamerPrivacy?.GetSettingsSnapshot();
        bool privacyDesktop = privacySettings is { } ps && StreamerPrivacyService.ShouldRedact(ps, "desktop");
        bool hideLocDesktop = privacyDesktop && privacySettings!.Value.HideLocation;
        bool hideCarrierDesktop = privacyDesktop && privacySettings!.Value.HideCarrier;
        bool hideTargetsDesktop = privacyDesktop && privacySettings!.Value.HideTargetsAndCmdr;
        bool hideCreditsDesktop = privacyDesktop && privacySettings!.Value.HideCredits;

        if (FlightChecklist is not null)
        {
            if (norm is "checklist" or "pre flight checklist" or "preflight checklist" or "checklist estandar" or "standard checklist" or "start standard checklist")
            {
                FlightChecklist.SelectProfile("standard");
                var snap = FlightChecklist.Current;
                return (true, string.IsNullOrWhiteSpace(snap.NextPendingLabel)
                    ? snap.StatusSummary
                    : $"{snap.ProfileName}: {snap.NextPendingLabel}");
            }
            if (norm is "checklist mineria" or "mining checklist" or "start mining checklist" or "iniciar checklist mineria")
            {
                FlightChecklist.SelectProfile("mining");
                var snap = FlightChecklist.Current;
                return (true, string.IsNullOrWhiteSpace(snap.NextPendingLabel)
                    ? snap.StatusSummary
                    : $"{snap.ProfileName}: {snap.NextPendingLabel}");
            }
            if (norm is "checklist exploracion" or "exploration checklist" or "expedition checklist" or "start exploration checklist" or "iniciar checklist exploracion")
            {
                FlightChecklist.SelectProfile("exploration");
                var snap = FlightChecklist.Current;
                return (true, string.IsNullOrWhiteSpace(snap.NextPendingLabel)
                    ? snap.StatusSummary
                    : $"{snap.ProfileName}: {snap.NextPendingLabel}");
            }
            if (norm is "checklist combate" or "combat checklist" or "start combat checklist" or "iniciar checklist combate")
            {
                FlightChecklist.SelectProfile("combat");
                var snap = FlightChecklist.Current;
                return (true, string.IsNullOrWhiteSpace(snap.NextPendingLabel)
                    ? snap.StatusSummary
                    : $"{snap.ProfileName}: {snap.NextPendingLabel}");
            }
            if (norm is "reset checklist" or "reiniciar checklist")
            {
                FlightChecklist.ResetChecks();
                var snap = FlightChecklist.Current;
                return (true, string.IsNullOrWhiteSpace(snap.NextPendingLabel)
                    ? snap.StatusSummary
                    : $"{snap.ProfileName} reset. Next: {snap.NextPendingLabel}");
            }
            if (norm is "check" or "checklist check" or "check siguiente" or "next check" or "next checklist" or "confirmado" or "checked")
            {
                var (checkedLbl, nextLbl, allDone) = FlightChecklist.CheckNextPending();
                if (allDone)
                    return (true, $"{(string.IsNullOrWhiteSpace(checkedLbl) ? "Checklist" : checkedLbl)} checked. All checks complete — cleared for launch!");
                return (true, $"{checkedLbl} checked. Next: {nextLbl}.");
            }
            if (norm.EndsWith(" check", StringComparison.Ordinal) || norm.StartsWith("check ", StringComparison.Ordinal))
            {
                var (matchedKw, checkedLbl, nextLbl, allDone) = FlightChecklist.CheckByKeyword(norm);
                if (matchedKw)
                {
                    return (true, allDone
                        ? $"{checkedLbl} checked. All checks complete — cleared for launch!"
                        : $"{checkedLbl} checked. Next: {nextLbl}.");
                }
            }
        }

        if (PlanetaryNav is not null)
        {
            if (!isSecondPass)
            {
                var coordMatch = CoordinateNavRegex().Match(rawPrompt);
                if (coordMatch.Success &&
                    double.TryParse(coordMatch.Groups[1].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double pLat) &&
                    double.TryParse(coordMatch.Groups[2].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out double pLon) &&
                    double.IsFinite(pLat) && double.IsFinite(pLon))
                {
                    var (ok, msg) = PlanetaryNav.SetTarget(pLat, pLon, "Voice Target");
                    string summary = ok ? $"Surface target locked. {PlanetaryNav.BuildVoiceStatusSummary()}" : msg;
                    return (true, RedactForDisplayIfPrivacyActive(summary));
                }
            }

            if (norm is "clear surface target" or "borrar destino de superficie" or "borrar coordenadas")
            {
                PlanetaryNav.ClearTarget();
                return (true, "Surface coordinates target cleared.");
            }

            if (norm is "surface target" or "bearing to target" or "rumbo al objetivo" or "glide status" or "angulo de descenso" or "estado del planeo")
                return (true, RedactForDisplayIfPrivacyActive(PlanetaryNav.BuildVoiceStatusSummary()));
        }

        if (RouteFeeder is not null &&
            norm is "next route system" or "siguiente salto" or "siguiente salto de ruta" or "copiar siguiente sistema" or "copy next system")
        {
            var (copied, sysName) = RouteFeeder.RequestCopyCurrent();
            var rf = RouteFeeder.Current;
            if (!copied || string.IsNullOrWhiteSpace(sysName))
                return (true, "No external route loaded in the Route Feeder.");

            string displaySys = hideLocDesktop ? StreamerPrivacyService.RedactedTag : sysName;
            string detailSuffix = string.IsNullOrWhiteSpace(rf.NextDetails)
                ? ""
                : $" Targets: {(hideLocDesktop ? StreamerPrivacyService.RedactedTag : rf.NextDetails)}.";
            return (true, $"Next route jump copied to clipboard: {displaySys} ({rf.RemainingCount} remaining).{detailSuffix}");
        }

        if (CarrierAnalytics is not null &&
            norm is "carrier upkeep" or "carrier runway" or "mantenimiento del portanaves" or "mantenimiento portanaves"
                or "carrier orders" or "ordenes del portanaves")
        {
            if (hideCarrierDesktop || hideCreditsDesktop)
                return (true, $"Carrier upkeep: {StreamerPrivacyService.RedactedTag}");
            return (true, RedactForDisplayIfPrivacyActive(CarrierAnalytics.BuildVoiceSummary()));
        }

        if (AntiXenoTactical is not null &&
            norm is "ax status" or "thargoid kills" or "caustic status" or "bajas thargoid" or "estado ax" or "estado caustico")
        {
            return (true, AntiXenoTactical.BuildVoiceSummary(forceHideCredits: hideCreditsDesktop));
        }

        if (SmugglingAndRareGoods is not null &&
            norm is "smuggling check" or "smuggling status" or "illicit cargo" or "protocolo contrabando" or "carga ilegal" or "contrabando")
        {
            return (true, SmugglingAndRareGoods.BuildSmugglingSummary());
        }

        if (SmugglingAndRareGoods is not null &&
            norm is "rare goods" or "rare route" or "mercancias raras" or "ruta de raras")
        {
            if (hideLocDesktop)
            {
                var rgSnap = SmugglingAndRareGoods.CurrentRareGoodsSnapshot;
                if (rgSnap.ActiveLots > 0)
                {
                    return (true, string.Create(
                        CultureInfo.InvariantCulture,
                        $"Tracking {rgSnap.TotalTons} tons across {rgSnap.ActiveLots} rare lots ({rgSnap.OptimalReadyCount} near optimal {rgSnap.OptimalTargetLy:0} light years). Origin: {StreamerPrivacyService.RedactedTag}."));
                }
            }
            return (true, RedactForDisplayIfPrivacyActive(SmugglingAndRareGoods.BuildRareGoodsSummary()));
        }

        if (norm is "nearby rare goods" or "nearest rare goods" or "find rare goods" or
            "materias raras cercanas" or "mercancias raras cercanas" or "raras cercanas" or "rare goods cerca")
        {
            if (hideLocDesktop)
                return (true, $"Nearby rare goods hidden under Streamer Privacy ({StreamerPrivacyService.RedactedTag}).");
            return (true, RareGoodsFinderCatalog.BuildNearbySummary(s.StarPos, s.CurrentSystem));
        }

        if (FieldNotes is not null &&
            norm is "list field notes" or "field notes" or "notas de campo" or "mis notas")
        {
            if (hideLocDesktop)
                return (true, $"Field notes location hidden ({StreamerPrivacyService.RedactedTag}).");
            return (true, RedactForDisplayIfPrivacyActive(FieldNotes.BuildVoiceSummary()));
        }

        if (GalnetPlayer is not null)
        {
            if (norm is "read galnet" or "play galnet" or "leer galnet" or "noticias galnet")
                return (true, GalnetPlayer.Play().Message);
            if (norm is "next galnet" or "siguiente noticia" or "siguiente galnet")
                return (true, GalnetPlayer.Next().Message);
            if (norm is "previous galnet" or "noticia anterior" or "galnet anterior")
                return (true, GalnetPlayer.Previous().Message);
            if (norm is "pause galnet" or "pausar galnet")
                return (true, GalnetPlayer.TogglePause().Message);
            if (norm is "stop galnet" or "parar galnet" or "detener galnet")
                return (true, GalnetPlayer.Stop().Message);
        }

        if (CommanderProfiles is not null &&
            norm is "active commander" or "commander profiles" or "comandante activo" or "perfiles de comandante")
        {
            if (hideTargetsDesktop)
                return (true, StreamerPrivacyService.MaskedCmdr);
            return (true, RedactForDisplayIfPrivacyActive(CommanderProfiles.BuildVoiceSummary()));
        }

        if (StreamerPrivacy is not null &&
            norm is "streamer mode" or "privacy mode" or "modo streamer" or "modo privacidad"
                or "streamer mode on" or "activar modo streamer" or "activar privacidad"
                or "streamer mode off" or "desactivar modo streamer" or "desactivar privacidad")
        {
            bool nextEnabled = norm.Contains(" on", StringComparison.Ordinal) || norm.StartsWith("activar", StringComparison.Ordinal)
                ? true
                : (norm.Contains(" off", StringComparison.Ordinal) || norm.StartsWith("desactivar", StringComparison.Ordinal)
                    ? false
                    : !StreamerPrivacy.GetSettings().Enabled);
            StreamerPrivacy.SetPrivacy(enabled: nextEnabled);
            var scope = StreamerPrivacy.GetSettings().Scope;
            return (true, nextEnabled
                ? $"Streamer Privacy Mode enabled ({scope})."
                : "Streamer Privacy Mode disabled.");
        }

        if (norm is "bulk sales tax" or "bulk tax" or "impuesto por volumen" or "penalizacion por volumen")
        {
            var taxSnap = BulkSalesTaxEvaluator.Evaluate(s);
            return (true, taxSnap.HasWarnings
                ? taxSnap.Summary
                : "No bulk sales tax warnings detected for your current hold and docked market.");
        }

        if (ShipIntegrity is not null &&
            norm is "ship integrity" or "integridad estructural" or "integridad de la nave" or "desgaste de casco")
        {
            var si = ShipIntegrity.Current;
            return (true, $"{si.ShipLabel}: {si.StatusSummary}");
        }

        if (norm is "stored modules" or "modulos almacenados" or "duplicados modulos")
        {
            var modAnalysis = StoredModulesOptimizerService.Analyze(s);
            return (true, modAnalysis.TotalCount > 0
                ? modAnalysis.Summary
                : "No stored modules recorded yet. Visit Outfitting or enable Frontier cAPI.");
        }

        if (norm is "passenger advisor" or "cabinas de pasajeros" or "turismo pasajeros")
        {
            var pax = PassengerAdvisorService.Evaluate(s, hideSensitiveLocation: hideLocDesktop, language: cfg.InterfaceLanguage);
            return (true, !string.IsNullOrWhiteSpace(pax.Summary)
                ? (string.IsNullOrWhiteSpace(pax.RiskBanner) ? pax.Summary : $"{pax.Summary} {pax.RiskBanner}")
                : "No passenger cabins or active passenger missions detected.");
        }

        if (AsteroidRespawns is not null &&
            norm is "asteroid respawn" or "asteroid respawns" or "mining respawn" or "regeneracion asteroides" or "respawn asteroides")
        {
            var respawns = AsteroidRespawns.GetSnapshot(language: cfg.InterfaceLanguage);
            if (respawns.Entries.Count == 0)
                return (true, respawns.Summary);
            string summaryText = hideLocDesktop ? $"Asteroid respawns: {respawns.Entries.Count}" : respawns.Summary;
            string top = string.Join(" | ", respawns.Entries.Take(3).Select(e =>
                $"{(hideLocDesktop ? StreamerPrivacyService.RedactedTag : e.RingOrBodyName)} [{e.HotspotMineral}]: {e.StatusBadge}"));
            return (true, $"{summaryText}. {top}");
        }

        if (norm is "astrophotography" or "astrofotografia" or "eclipse" or "eclipses")
        {
            var astro = AstrophotographyService.Evaluate(s, language: cfg.InterfaceLanguage);
            if (astro.OpportunityCount == 0)
                return (true, RedactForDisplayIfPrivacyActive(astro.Summary));
            string top = string.Join(" | ", astro.Opportunities.Take(3).Select(static o => $"{o.KindBadge}: {o.PrimaryBody} / {o.SecondaryBody} ({o.EtaDisplay}, {o.ScoreDisplay})"));
            return (true, RedactForDisplayIfPrivacyActive($"{astro.Summary}. {top}"));
        }

        if (norm is "synthesis" or "sintesis" or "jumponium" or "inyecciones fsd")
        {
            var syn = SynthesisAdvisorService.Evaluate(s, cfg.InterfaceLanguage);
            return (true, string.IsNullOrWhiteSpace(syn.EdgeWarningBanner) ? syn.Summary : $"{syn.Summary} — {syn.EdgeWarningBanner}");
        }

        if (NotorietyTracker is not null && norm is "notoriety" or "notoriedad")
        {
            var notSnap = NotorietyTracker.GetSnapshot(cfg.InterfaceLanguage);
            return (true, notSnap.Summary);
        }

        if (SlfCrewTracker is not null &&
            norm is "slf crew" or "npc crew" or "piloto npc" or "caza npc" or "tripulacion npc")
        {
            var crewSnap = SlfCrewTracker.GetSnapshot(cfg.InterfaceLanguage, hideCredits: hideCreditsDesktop);
            return (true, string.IsNullOrWhiteSpace(crewSnap.WarningBanner) ? crewSnap.ActivePilotSummary : $"{crewSnap.WarningBanner} {crewSnap.ActivePilotSummary}");
        }

        if (CombatPostMortem is not null &&
            norm is "post mortem" or "postmortem" or "combat report" or "informe combate" or "informe post mortem")
        {
            var pmSnap = CombatPostMortem.GetSnapshot(hideSensitiveLocation: hideLocDesktop, language: cfg.InterfaceLanguage, hideTargetsAndCmdr: hideTargetsDesktop);
            return (true, pmSnap.Summary);
        }

        if (BuckyballTimer is not null &&
            norm is "buckyball" or "splits" or "speedrun" or "docking record" or "record atraque" or "cronometro")
        {
            var buckySnap = BuckyballTimer.GetSnapshot(hideSensitiveLocation: hideLocDesktop, language: cfg.InterfaceLanguage);
            return (true, buckySnap.Summary);
        }

        if (norm is "unlock roadmap" or "engineers roadmap" or "tech broker" or "desbloqueos" or "ruta ingenieros")
        {
            var roadSnap = UnlockRoadmapService.Evaluate(s, cfg.InterfaceLanguage);
            return (true, roadSnap.Summary);
        }

        if (RebuyAudit is not null &&
            norm is "at risk" or "capital en riesgo" or "en riesgo" or "at risk capital")
        {
            if (hideCreditsDesktop)
                return (true, $"At-Risk Capital: {StreamerPrivacyService.RedactedTag}");
            return (true, RedactForDisplayIfPrivacyActive(RebuyAudit.Current.AtRiskSummary));
        }

        if (AfkGuardian is not null &&
            norm is "afk guardian" or "modo afk" or "vigilancia afk")
        {
            return (true, AfkGuardian.GetSnapshot(cfg.InterfaceLanguage).Summary);
        }

        if (ShipIntegrity is not null &&
            norm is "paintjob" or "pintura" or "paint guard" or "proteger pintura")
        {
            var si = ShipIntegrity.Current;
            return (true, string.IsNullOrWhiteSpace(si.PaintGuardMessage) ? si.StatusSummary : si.PaintGuardMessage);
        }

        if (norm is "quick flip" or "gangas" or "bargains")
        {
            return (true, StationQuickFlipEvaluator.Evaluate(s, cfg.InterfaceLanguage, hideSensitiveLocation: hideLocDesktop).Summary);
        }

        if (norm is "pad size" or "tamano pista" or "outpost")
        {
            return (true, PadSizeGuardEvaluator.Evaluate(s, cfg.InterfaceLanguage, _spanshService.State.Snapshot, hideSensitiveLocation: hideLocDesktop).Summary);
        }

        if (norm is "jump sandbox" or "simulador salto")
        {
            var sbTel = ShipAutonomyService.BuildJumpSandboxTelemetry(s);
            var sbCur = ShipAutonomyService.SimulateJumpSandbox(sbTel, sbTel.CurrentCargoTons, sbTel.FuelMainTons);
            var sbFull = ShipAutonomyService.SimulateJumpSandbox(sbTel, sbTel.CargoCapacityTons, sbTel.FuelMaxTons);
            return (true, string.Create(
                CultureInfo.InvariantCulture,
                $"Jump Sandbox: Current {sbCur.SingleJumpLy:0.0} LY ({sbCur.MaxJumpsRemaining} jumps) · Full {sbTel.CargoCapacityTons}t {sbFull.SingleJumpLy:0.0} LY"));
        }

        if (CadetTutor is not null &&
            norm is "cadet mode" or "modo cadete" or "tutor" or "cadet tutor")
        {
            return (true, CadetTutor.GetSnapshot(cfg.InterfaceLanguage).Summary);
        }

        if (CqcTracker is not null &&
            norm is "cqc" or "arena" or "cqc stats" or "estadisticas cqc")
        {
            return (true, CqcTracker.GetSnapshot(cfg.InterfaceLanguage, hideCredits: hideCreditsDesktop).Summary);
        }

        if (CodexTracker is not null &&
            norm is "codex" or "codice" or "codex tracker" or "rastreador codice")
        {
            return (true, CodexTracker.GetSnapshot(hideLocDesktop, cfg.InterfaceLanguage).Summary);
        }

        if (LoreRadar is not null &&
            norm is "lore radar" or "lore" or "generation ship" or "inra" or "radar de lore")
        {
            return (true, LoreRadar.GetSnapshot(hideLocDesktop, cfg.InterfaceLanguage).Summary);
        }

        var farmMatch = FarmMaterialRegex().Match(norm);
        if (farmMatch.Success)
        {
            var entry = MaterialFarmingCatalog.FindBestMatch(farmMatch.Groups[1].Value);
            return (true, $"{entry.DisplayName}: {entry.BestMethod} at {entry.ReferenceSystem} ({entry.BodyOrCondition}). Tip: {entry.ProTip}");
        }

        if (norm is "combustible" or "nivel de combustible" or "cuanto combustible" or "cuanto combustible tengo" or "combustible tengo" or "combustible queda"
            or "fuel" or "fuel level" or "how much fuel" or "how much fuel left" or "fuel left"
            or "carburant" or "niveau de carburant" or "treibstoff" or "treibstoffstand"
            or "топливо" or "сколько топлива" or "combustivel" or "nivel de combustivel")
        {
            if (!double.IsFinite(s.FuelMax) || s.FuelMax <= 0 || !double.IsFinite(s.FuelMain)) return (false, "");
            double pct = Math.Clamp((s.FuelMain / s.FuelMax) * 100.0, 0, 100);
            return (true, string.Format(cult, ops["covasInstantFuel"], pct.ToString("0", cult), s.FuelMain.ToString("0.0", cult), s.FuelMax.ToString("0.0", cult)));
        }

        if (norm is "casco" or "estado del casco" or "como esta el casco" or "integridad del casco"
            or "hull" or "hull status" or "hull integrity" or "escudos" or "shields"
            or "coque" or "etat de la coque" or "hulle" or "hullenintegritat"
            or "корпус" or "целостность корпуса" or "integridade do casco")
        {
            if (!double.IsFinite(s.HullHealth)) return (false, "");
            string shields = s.ShieldsUp ? ops["covasInstantShieldsOnline"] : ops["covasInstantShieldsOffline"];
            return (true, string.Format(cult, ops["covasInstantHull"], s.HullHealth.ToString("0", cult), shields));
        }

        if (norm is "plataforma" or "que plataforma" or "que plataforma tengo" or "donde aterrizo" or "plataforma tengo"
            or "landing pad" or "which landing pad" or "where do i land"
            or "aire d atterrissage" or "landeplatz" or "площадка" or "посадочная площадка" or "onde pouso")
        {
            if (s.AssignedLandingPad is int pad && pad > 0)
            {
                var padInfo = LandingPadLocatorService.Resolve(pad, s.AssignedLandingStationType);
                return (true, padInfo.FormatGuidance(cfg.InterfaceLanguage));
            }
            return (true, ops["covasInstantNoPad"]);
        }

        if (norm is "saltos" or "cuantos saltos" or "cuantos saltos quedan" or "saltos restantes" or "saltos quedan"
            or "jumps" or "jumps left" or "jumps remaining" or "how many jumps left"
            or "sauts" or "combien de sauts" or "sprunge" or "wie viele sprunge"
            or "прыжки" or "сколько прыжков" or "quantos saltos" )
        {
            int curIdx = s.NavRoute.FindIndex(static w => w.IsCurrentSystem);
            int rem = Math.Max(0, s.NavRoute.Count - 1 - Math.Max(0, curIdx));
            if (rem == 0)
                return (true, ops["covasInstantNoRoute"]);
            string tpl = s.RouteHasNoFuelStar ? ops["covasInstantJumpsNoFuel"] : ops["covasInstantJumps"];
            return (true, string.Format(cult, tpl, rem));
        }

        if (norm is "creditos" or "cuantos creditos" or "cuantos creditos tengo" or "saldo" or "mi saldo" or "creditos tengo"
            or "credits" or "balance" or "how many credits" or "my credits"
            or "combien de credits" or "wie viele credits" or "кредиты" or "сколько кредитов" or "quantos creditos")
        {
            string val = hideCreditsDesktop ? StreamerPrivacyService.RedactedTag : s.Credits.ToString("N0", cult);
            return (true, string.Format(cult, ops["covasInstantCredits"], val));
        }

        if (norm is "donde estoy" or "en que sistema estoy" or "sistema actual" or "ubicacion" or "mi ubicacion"
            or "where am i" or "current system" or "my location"
            or "ou suis je" or "systeme actuel" or "wo bin ich" or "aktuelles system"
            or "где я" or "текущая система" or "onde estou" or "sistema atual")
        {
            if (hideLocDesktop)
                return (true, string.Format(cult, ops["covasInstantLocation"], StreamerPrivacyService.RedactedTag));
            string sys = string.IsNullOrWhiteSpace(s.CurrentSystem) ? "---" : s.CurrentSystem;
            if (!string.IsNullOrWhiteSpace(s.StationName))
                return (true, string.Format(cult, ops["covasInstantLocationDocked"], sys, s.StationName));
            if (!string.IsNullOrWhiteSpace(s.BodyName))
                return (true, string.Format(cult, ops["covasInstantLocationBody"], sys, s.BodyName));
            return (true, string.Format(cult, ops["covasInstantLocation"], sys));
        }

        if (norm is "carga" or "cuanta carga" or "cuanta carga llevo" or "bodega" or "estado de la bodega" or "carga llevo"
            or "cargo" or "how much cargo" or "cargo hold"
            or "soute" or "fracht" or "frachtraum" or "груз" or "трюм" or "porao" or "quanta carga")
        {
            string amount = s.CargoCapacity > 0 ? $"{s.CargoUsed}/{s.CargoCapacity}" : s.CargoUsed.ToString(cult);
            return (true, string.Format(cult, ops["covasInstantCargo"], amount));
        }

        if (norm is "drones" or "cuantos drones" or "cuantos drones llevo" or "drones llevo"
            or "limpets" or "how many limpets" or "combien de drones" or "drohnen" or "дроны" or "сколько дронов" or "quantos drones")
        {
            return (true, string.Format(cult, ops["covasInstantLimpets"], s.LimpetCount));
        }

        if (norm is "valor sin vender" or "cuanto llevo en exploracion" or "valor de exploracion" or "exobiologia acumulada"
            or "unsold exploration" or "exploration value" or "exobiology value"
            or "donnees non vendues" or "unverkaufte daten" or "непроданные данные" or "dados nao vendidos")
        {
            if (hideCreditsDesktop)
            {
                return (true, string.Format(
                    cult,
                    ops["covasInstantUnsold"],
                    StreamerPrivacyService.RedactedTag,
                    StreamerPrivacyService.RedactedTag,
                    StreamerPrivacyService.RedactedTag));
            }
            long total = JournalEventHelpers.SaturatingAdd(s.UnsoldCartographyCredits, s.UnsoldExobiologyCredits, 0, 0);
            return (true, string.Format(
                cult,
                ops["covasInstantUnsold"],
                total.ToString("N0", cult),
                s.UnsoldCartographyCredits.ToString("N0", cult),
                s.UnsoldExobiologyCredits.ToString("N0", cult)));
        }

        if (norm is "objetivo" or "a quien apunto" or "quien es mi objetivo" or "estado del objetivo"
            or "target" or "current target" or "target status"
            or "cible" or "ziel" or "цель" or "alvo")
        {
            if (s.CurrentTarget is null ||
                (string.IsNullOrWhiteSpace(s.CurrentTarget.Ship) && string.IsNullOrWhiteSpace(s.CurrentTarget.PilotName)))
                return (true, ops["covasInstantNoTarget"]);
            return (true, _queryExecutor.QueryCurrentTargetReport(s));
        }

        if (norm is "siguiente estrella" or "es repostable" or "estrella repostable"
            or "next star" or "is next star scoopable"
            or "prochaine etoile" or "nachster stern" or "следующая звезда" or "proxima estrela")
        {
            if (string.IsNullOrWhiteSpace(s.JumpTargetSystem))
                return (true, ops["covasInstantNoJumpTarget"]);
            string cls = string.IsNullOrWhiteSpace(s.JumpTargetStarClass) ? "?" : s.JumpTargetStarClass;
            string tpl = s.JumpTargetIsScoopable ? ops["covasInstantNextStarScoop"] : ops["covasInstantNextStarNoScoop"];
            return (true, string.Format(cult, tpl, s.JumpTargetSystem, cls));
        }

        // 1. UTC / Galactic time
        if (norm is "hora" or "hora utc" or "hora galactica" or "que hora es" or "utc"
            or "time" or "what time is it" or "what time it is" or "time is it" or "time it is" or "utc time" or "galactic time"
            or "heure" or "quelle heure est il" or "uhrzeit" or "wie spat ist es"
            or "время" or "сколько времени" or "que horas sao" or "hora atual")
        {
            return (true, string.Format(cult, ops["covasInstantUtcTime"], DateTimeOffset.UtcNow.ToString("HH:mm", cult)));
        }

        // 2. Active missions & next expiry
        if (norm is "misiones" or "misiones activas" or "cuantas misiones" or "proxima mision"
            or "missions" or "active missions" or "how many missions" or "next mission"
            or "missionen" or "aktive missionen" or "миссии" or "активные миссии"
            or "missoes" or "missoes ativas")
        {
            if (s.ActiveMissions.Count == 0)
                return (true, ops["covasInstantNoMissions"]);

            var nextMission = s.ActiveMissions
                .OrderBy(static m => m.Expiry ?? DateTimeOffset.MaxValue)
                .First();
            string nextName = OperationsTranslations.MissionName(nextMission, cfg.InterfaceLanguage);
            string rem = OperationsTranslations.Remaining(nextMission.Expiry, cfg.InterfaceLanguage);
            return (true, string.Format(cult, ops["covasInstantMissions"], s.ActiveMissions.Count, nextName, rem));
        }

        // 3. Body / Surface gravity
        if (norm is "gravedad" or "que gravedad" or "que gravedad hay" or "gravedad del planeta"
            or "gravity" or "surface gravity" or "body gravity"
            or "gravite" or "schwerkraft" or "гравитация" or "gravidade")
        {
            double? grav = s.ApproachBodyGravityG ?? s.Gravity;
            if (!grav.HasValue || !double.IsFinite(grav.Value) || grav.Value <= 0)
                return (true, ops["covasInstantNoGravity"]);
            return (true, string.Format(cult, ops["covasInstantGravity"], grav.Value.ToString("0.00", cult)));
        }

        // 4. Exobiology active sample tracker
        if (norm is "exobiologia" or "muestras" or "estado exobiologia"
            or "exobiology" or "exo samples" or "bio samples"
            or "exobiologie" or "экзобиология" or "образцы" or "amostras")
        {
            if (s.ExobiologyTracker is not { } exo)
                return (true, ops["covasInstantNoExo"]);
            double curDist = double.IsFinite(exo.CurrentDistanceMeters) ? exo.CurrentDistanceMeters : 0;
            double reqDist = double.IsFinite(exo.RequiredDistanceMeters) ? exo.RequiredDistanceMeters : 0;
            return (true, string.Format(
                cult,
                ops["covasInstantExo"],
                exo.Species,
                exo.SamplesCollected,
                curDist.ToString("0", cult),
                reqDist.ToString("0", cult)));
        }

        // 5. Active alerts
        if (norm is "alertas" or "hay alertas" or "alertas activas"
            or "alerts" or "active alerts" or "any alerts"
            or "alertes" or "warnungen" or "оповещения" or "тревоги" or "alertas ativos")
        {
            var active = _alertService?.ActiveAlerts;
            if (active is null || active.Count == 0)
                return (true, ops["covasInstantNoAlerts"]);
            string titles = string.Join(", ", active.Take(3).Select(static a => a.Title));
            return (true, string.Format(cult, ops["covasInstantAlerts"], active.Count, titles));
        }

        // 6. Fleet Carrier status & tritium
        if (norm is "carrier" or "portanaves" or "mi portanaves" or "estado del carrier"
            or "fleet carrier" or "my carrier" or "carrier status"
            or "porte vaisseau" or "flottentrager" or "авианосец" or "флотоносец" or "porta naves" or "meu carrier")
        {
            var fc = s.Carrier;
            if (fc is null || (string.IsNullOrWhiteSpace(fc.Name) && string.IsNullOrWhiteSpace(fc.Callsign)))
                return (true, ops["covasInstantNoCarrier"]);
            string label = !string.IsNullOrWhiteSpace(fc.Name) ? fc.Name : fc.Callsign;
            string sysName = string.IsNullOrWhiteSpace(fc.System) ? "?" : fc.System;
            long fuel = fc.Fuel ?? 0;
            return (true, string.Format(cult, ops["covasInstantCarrier"], label, sysName, fuel.ToString("N0", cult)));
        }

        // 7. Cockpit Radio status / play / stop
        if (CockpitRadio is { } radio)
        {
            if (norm is "para la radio" or "deten la radio" or "apaga la radio"
                or "stop radio" or "stop the radio" or "turn off radio"
                or "arrete la radio" or "radio stopp" or "останови радио" or "выключи радио" or "para o radio")
            {
                radio.Stop();
                return (true, ops["covasInstantRadioStopped"]);
            }
            if (norm is "pon la radio" or "enciende la radio" or "pon radio"
                or "play radio" or "start radio" or "turn on radio"
                or "allume la radio" or "radio an" or "включи радио" or "liga o radio")
            {
                if (!AudioPlaybackHelper.IsLocalOutputSupported || !AudioPlaybackHelper.IsRadioStreamDecoderSupported)
                    return (true, "Local cockpit radio playback requires local audio output and Windows Media Foundation or ffmpeg on Linux.");

                _ = radio.PlayAsync().ContinueWith(
                    static t => AppDiagnosticsLogger.ExternalFailure("AI Copilot Radio", "Failed starting cockpit radio playback.", t.Exception!.GetBaseException()),
                    CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted,
                    TaskScheduler.Default);
                var st = radio.GetStatus();
                return (true, string.Format(cult, ops["covasInstantRadioPlaying"], st.StationName, st.FrequencyMhz));
            }
            if (norm is "que suena" or "que emisora suena" or "estado de la radio" or "radio"
                or "what is playing" or "radio status"
                or "quelle station" or "welcher sender" or "какое радио" or "qual radio")
            {
                var st = radio.GetStatus();
                return st.IsPlaying
                    ? (true, string.Format(cult, ops["covasInstantRadioPlaying"], st.StationName, st.FrequencyMhz))
                    : (true, ops["covasInstantRadioStopped"]);
            }
        }

        // 8. Current system stations (from live telemetry + cached Spansh snapshot)
        if (norm is "estaciones" or "que estaciones hay" or "estaciones del sistema" or "estaciones aqui"
            or "stations" or "system stations" or "stations in system"
            or "stationen" or "станции" or "estacoes")
        {
            var stations = UnifiedDataMerger.BuildUnifiedStations(s, hideLocDesktop ? null : _spanshService.State.Snapshot);
            if (stations.Count == 0)
                return (true, ops["covasInstantNoStations"]);
            string names = hideLocDesktop
                ? StreamerPrivacyService.RedactedTag
                : string.Join(", ", stations.Take(4).Select(static st => st.Name));
            return (true, string.Format(cult, ops["covasInstantStations"], stations.Count, names));
        }

        // 9. Offline Spansh faction lookup ("faccion <name>" / "faction <name>")
        if (cfg.EnableSpanshFactionsDump && SpanshFactionsDump is not null && !rawPrompt.Contains('?'))
        {
            string? factionPrefix = null;
            foreach (string pfx in FactionQueryPrefixes)
            {
                if (norm.StartsWith(pfx, StringComparison.Ordinal) && norm.Length > pfx.Length + 1)
                {
                    factionPrefix = pfx;
                    break;
                }
            }
            if (factionPrefix is not null)
            {
                string query = norm[factionPrefix.Length..].Trim();
                if (!string.IsNullOrWhiteSpace(query))
                    return (true, RedactForDisplayIfPrivacyActive(_queryExecutor.QuerySpanshFactionReport(query)));
            }
        }

        // 10. Flight Safety (SCO / SRV Copilot) & SAR / Megaship maintenance
        if (norm is "sco" or "estado sco" or "sco status" or "srv copilot" or "estado srv" or "sar" or "carga sar" or "rescate" or "search and rescue" or "megaship")
        {
            return (true, RedactForDisplayIfPrivacyActive(_queryExecutor.QueryFlightSafetyAndSar(_fileWatcher.State, s, hideLocDesktop)));
        }

        // 11. Canopy Breach / Emergency Rescue
        if (norm is "emergencia" or "emergency" or "oxigeno" or "oxygen" or "canopy" or "cabina rota" or "fuel rats" or "hull seals")
        {
            return (true, RedactForDisplayIfPrivacyActive(_queryExecutor.QueryEmergencyRescue(s, hideLocDesktop)));
        }

        // 12. Ground Conflict Zone (GCZ)
        if (norm is "gcz" or "zona de conflicto terrestre" or "ground cz" or "ground conflict" or "combate terrestre")
        {
            return (true, RedactForDisplayIfPrivacyActive(_queryExecutor.QueryGroundCz(hideLocDesktop, hideCreditsDesktop)));
        }

        // 13. Session Profitability Ledger
        if (norm is "libro mayor" or "session ledger" or "ledger" or "rentabilidad" or "cr h" or "creditos por hora" or "credits per hour")
        {
            return (true, RedactForDisplayIfPrivacyActive(_queryExecutor.QueryOperationalReport("session", s)));
        }

        // 14. At-Risk Capital
        if (norm is "capital en riesgo" or "en riesgo" or "at risk" or "at risk capital" or "rebuy risk")
        {
            return (true, RedactForDisplayIfPrivacyActive(_queryExecutor.QueryAtRiskCapital(s, hideCreditsDesktop)));
        }

        // 15. Wingman Sync status
        if (norm is "ala" or "wing" or "wing sync" or "estado del ala" or "companeros de ala" or "wingmen")
        {
            return (true, RedactForDisplayIfPrivacyActive(_queryExecutor.QueryWingSync(hideLocDesktop, hideTargetsDesktop)));
        }

        // 16. Outfitting Build Comparator
        if (norm is "comparar build" or "build compare" or "build comparator" or "comparador de build" or "piezas que faltan")
        {
            return (true, RedactForDisplayIfPrivacyActive(_queryExecutor.QueryBuildComparator(hideLocDesktop)));
        }

        // 17. Jump Range Sandbox (unladen / empty cargo)
        if (norm is "salto sin carga" or "salto vacio" or "unladen jump" or "jump sandbox" or "rango vacio")
        {
            return (true, _queryExecutor.QueryJumpSandbox("empty", s));
        }

        // 18. Controls Trainer lookup ("que tecla <accion>" / "what key <action>" / "bind for <action>")
        if (!rawPrompt.Contains('?'))
        {
            string? keyQuery = null;
            foreach (string pfx in new[] { "que tecla ", "what key ", "which key ", "bind for ", "binding for ", "quelle touche ", "welche taste ", "какая клавиша ", "qual tecla " })
            {
                if (norm.StartsWith(pfx, StringComparison.Ordinal) && norm.Length > pfx.Length + 1)
                {
                    keyQuery = norm[pfx.Length..].Trim();
                    break;
                }
            }
            if (!string.IsNullOrWhiteSpace(keyQuery))
                return (true, _queryExecutor.QueryControlsTrainer(keyQuery));
        }

        // 19. System Health & Flight Recorder status
        if (norm is "salud del sistema" or "system health" or "estado grabadora" or "flight recorder" or "grabadora de vuelo")
        {
            return (true, _queryExecutor.QuerySystemHealthAndRecorder(hideLocDesktop));
        }

        return (false, "");
    }
}
