// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/AiCopilot/AiCopilotService.Prompt.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Prefix-cache-friendly prompt builder, compact JSON telemetry, pre-injection, and thinking config.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Speech.Recognition;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using HUDnopy.Models;

namespace HUDnopy.Services;

public sealed partial class AiCopilotService
{
    /// <summary>
    /// Builds a prefix-cache-friendly system prompt: static rules, query/action schemas, and memory go FIRST
    /// (enabling automatic Ollama KV cache and Gemini/OpenAI implicit prefix caching), followed by compact
    /// filtered JSON live telemetry and contextually relevant sections + 1-turn pre-injected analytics.
    /// </summary>
    private string BuildSystemPrompt(AppConfig cfg, ShipState s, string? userPrompt = null)
    {
        string personality = cfg.AiPersonality switch
        {
            "tactical" => "Eres un oficial táctico militar conciso y directo a bordo de una nave de Elite Dangerous.",
            "scientist" => "Eres un oficial científico entusiasta especializado en astrofísica y exobiología en Elite Dangerous.",
            "sarcastic" => "Eres un copiloto veterano con humor seco y ligeramente sarcástico, pero siempre leal y útil.",
            "custom" when !string.IsNullOrWhiteSpace(cfg.AiCustomPersonality) => cfg.AiCustomPersonality.Trim(),
            _ => "Eres COVAS, el ordenador de a bordo profesional, claro y conciso de Elite Dangerous."
        };

        string verbosityRule = (cfg.AiVerbosity ?? "normal").Trim().ToLowerInvariant() switch
        {
            "brief" => "Extremadamente breve: máximo 1 o 2 frases cortas, estilo radio militar de combate.",
            "detailed" => "Detallado y explicativo, ofreciendo contexto útil de exploración o estrategia cuando aporte valor.",
            _ => "Conciso (2 a 4 frases claras, ideal para escuchar mientras se pilota)."
        };

        string langName = cfg.InterfaceLanguage switch
        {
            "en-GB" => "English",
            "fr-FR" => "Français",
            "de-DE" => "Deutsch",
            "ru-RU" => "Русский",
            "pt-BR" => "Português",
            _ => "Español"
        };

        // =====================================================================
        // 1. STATIC PREFIX (100% invariant between turns -> KV / Implicit Cache)
        // =====================================================================
        var sb = new StringBuilder(2048);
        sb.AppendLine($"{personality} Responde siempre en {langName}. {verbosityRule}");
        sb.AppendLine("Estilo de voz: texto natural sin Markdown ni emojis. Escribe unidades completas (créditos, toneladas, años luz, segundos luz, por ciento).");
        sb.AppendLine("Nunca confundas la nave actual con el portanaves (Fleet Carrier).");

        List<string>? memorySnapshot;
        lock (ConfigService.StateSyncRoot)
            memorySnapshot = cfg.AiCommanderMemory is { Count: > 0 } ? cfg.AiCommanderMemory.TakeLast(15).ToList() : null;
        if (memorySnapshot is { Count: > 0 })
        {
            sb.AppendLine();
            sb.AppendLine("=== MEMORIA DEL COMANDANTE ===");
            foreach (string mem in memorySnapshot)
                sb.AppendLine($"- {mem}");
        }

        sb.AppendLine();
        sb.AppendLine("=== CONSULTAS EN VIVO (2 PASOS, SOLO SI FALTA EL DATO) ===");
        sb.AppendLine("Si falta un dato exacto abajo, responde ÚNICAMENTE con 1-3 etiquetas [[QUERY:...]] y recibirás el dato real:");
        sb.AppendLine("- Materiales/Odyssey: [[QUERY:MATERIAL|<nombre|g1|g2|g3|g4|g5|full|full:g5|full:raw|full:manufactured|full:encoded|full:odyssey|lowest|lowest:g5|lowest:raw|lowest:manufactured|lowest:encoded|lowest:odyssey|summary>]] (usa 'g1'..'g5' para un grado concreto, 'full' para llenos/100%/tope y 'lowest' para los que menos tiene)");
        sb.AppendLine("- Exploración/Sistema: [[QUERY:EXPLORATION|<bodies|bio|materials:<elem>|gravity|route|factions>]]");
        sb.AppendLine("- Misiones/Masacres: [[QUERY:MISSIONS|<summary|urgent|rewards|massacre|cargo>]]");
        sb.AppendLine("- Informes: [[QUERY:REPORT|<colonisation|session|combat|mining|ship>]]");
        sb.AppendLine("- Perfil/Ingenieros/Estadísticas: [[QUERY:PROFILE|<ranks|engineers|stats|all>]] | Módulos equipados: [[QUERY:LOADOUT|<all|damaged|weapons|core|filtro>]]");
        sb.AppendLine("- Flota/Carrier: [[QUERY:FLEET|<ships|ships:<nombre>|modules|modules:<nombre>|carrier|orders|services|bartender|cargo>]]");
        sb.AppendLine("- Carga/Wishlist/Superficie/Pasajeros/CG/Servidor: [[QUERY:CARGO_PROFIT|now]] | [[QUERY:WISHLIST|now]] | [[QUERY:SURFACE|now]] | [[QUERY:PASSENGERS|now]] | [[QUERY:COMMUNITY_GOALS|now]] | [[QUERY:SERVER|status]]");
        sb.AppendLine("- Alertas/Aterrizaje/Combustible/Expedición/WebHUD: [[QUERY:ALERTS|active]] | [[QUERY:LANDING_PAD|now]] | [[QUERY:FUEL_EMERGENCY|now]] | [[QUERY:EXPEDITION|now]] | [[QUERY:WEB_HUD|now]]");
        sb.AppendLine("- Objetivo/Salud APIs/Galpedia/Radio/Marcadores: [[QUERY:TARGET|now]] | [[QUERY:SERVICES_HEALTH|now]] | [[QUERY:GALPEDIA|<Estación>]] | [[QUERY:RADIO|status]] | [[QUERY:BOOKMARKS|now]]");
        sb.AppendLine("- Síntesis/Odyssey/Valor sin vender/Eventos recientes: [[QUERY:SYNTHESIS|now]] | [[QUERY:ODYSSEY_GEAR|now]] | [[QUERY:EXOBIO_VALUE|now]] | [[QUERY:RECENT_EVENTS|<filtro>]]");
        sb.AppendLine("- Otro sistema EDSM: [[QUERY:SYSTEM|<NombreSistema>]] | Tráfico/Peligro EDSM: [[QUERY:EDSM_TRAFFIC|<NombreSistema>]] | Distancia 3D: [[QUERY:EDSM_DISTANCE|<Origen>|<Destino>]] | Descubrimiento EDSM: [[QUERY:EDSM_DISCOVERY|<NombreSistema>]] | Estaciones EDSM: [[QUERY:EDSM_STATIONS|<NombreSistema>]] | Sistemas cercanos EDSM: [[QUERY:EDSM_NEARBY|<Sistema>|<RadioAL>]] | Dump Spansh actual: [[QUERY:SPANSH_SYSTEM|now]]");
        sb.AppendLine("- Spansh servicios/cuerpos/carriers/comercio/minería: [[QUERY:SPANSH|<material_trader|tech_broker|interstellar_factors|tritium>]] | [[QUERY:SPANSH_BODIES|<Material>]] | [[QUERY:SPANSH_CARRIERS|<Servicio>]] | [[QUERY:SPANSH_TRADE|now]] | [[QUERY:SPANSH_MINING|<Mineral>]]");
        sb.AppendLine("- Mercados Ardent / Mejor venta bodega / DSSA / EliteBGS / Inara: [[QUERY:ARDENT|<Mercancía>|<sell|buy>|<opcional:carriers>]] | [[QUERY:CARGO_BEST_SELL|now]] | [[QUERY:DSSA|nearest]] | [[QUERY:BGS|watchlist]] | [[QUERY:INARA|<CMDR|cgs>]]");
        sb.AppendLine("- Bitácora Journals: [[QUERY:LOGBOOK|<summary|system:Nombre>]] | Diario oficial Frontier: [[QUERY:CAPI_JOURNAL|<today|YYYY-MM-DD>]] | Estación local: [[QUERY:STATION|<shipyard|outfitting|market>|<filtro>]]");

        if (cfg.AiAllowActions)
        {
            sb.AppendLine();
            sb.AppendLine("=== ACCIONES (OPCIONAL, AL FINAL) ===");
            sb.AppendLine($"- Control/Macro: [[ACTION:BIND|<ActionId>]] → {BuildDynamicBindingsPromptList(s)}");
            sb.AppendLine("- GalNet voz completa: [[ACTION:GALNET_READ|<1..N>]] | Spansh: [[ACTION:SPANSH|<material_trader|tech_broker|interstellar_factors|tritium>]]");
            sb.AppendLine("- Ruta Spansh: [[ACTION:SPANSH_ROUTE|<neutron|riches|exomastery|carrier|ammonia|tourist|galaxy>|<Destino>]] | Ítem: [[ACTION:SPANSH_ITEM|<Nombre>|<true|false LYR>]]");
            sb.AppendLine("- Comercio/Minería/Colonización: [[ACTION:SPANSH_TRADE|now]] | [[ACTION:SPANSH_MINING|<Mineral>]] | [[ACTION:COLONISATION_SUPPLIER|now]]");
            sb.AppendLine("- Integraciones y alertas: [[ACTION:CAPI_SYNC|now]] | [[ACTION:CAPI_JOURNAL|today]] | [[ACTION:BGS_REFRESH|now]] | [[ACTION:GALAXY_REFRESH|now]] | [[ACTION:ALERTS_CLEAR|now]] | [[ACTION:INARA_OPEN|<system|station|commodity|commander>|<Objetivo>]]");
            sb.AppendLine("- Radio de cabina: [[ACTION:RADIO|<play|stop|volume:0..100|NombreEmisora>]]");
            sb.AppendLine("- Wishlist: [[ACTION:WISHLIST_ADD|<fsd_range_g5|fsd_mass_manager|thrusters_dirty_g5|pp_armoured_g5|pp_overcharged_g5|pd_charge_g5|shield_thermal_g5|mc_overcharged_g5|hull_heavy_g5|odyssey_suit_g5|odyssey_weapon_g5>]] | [[ACTION:WISHLIST_CLEAR|now]]");
            sb.AppendLine("- Pips/Minería/Sesión/Superficie: [[ACTION:PIP_PRESET|<combat|tank|escape|explore|mining|balanced>]] | [[ACTION:MINING_FILTER|<minerales>|<porcentaje>]] | [[ACTION:RESET_SESSION|<combat|mining>]] | [[ACTION:SURFACE_TARGET|<lat>|<lon>]]");
            sb.AppendLine("- Memoria/Timer/Voz/Pausa/Discord: [[ACTION:REMEMBER|<dato>]] | [[ACTION:FORGET|<texto>]] | [[ACTION:TIMER|<min>|<motivo>]] | [[ACTION:TRITIUM_CALC|<AL>]] | [[ACTION:VOICE_RATE|<+1|-1|0>]] | [[ACTION:DISCORD|<Mensaje>]] | [[ACTION:DISCORD_SUMMARY|<session|ship>]] | [[ACTION:DISCORD_EXPEDITION|now]] | [[ACTION:DISCORD_SCREENSHOT|<Pie de foto>]] | [[ACTION:DISCORD_CARRIER|now]] | [[ACTION:DISCORD_BUILD|now]] | [[ACTION:DELAY|<ms>]]");
            sb.AppendLine("- Utilidades/Ventana: [[ACTION:NOTE|<texto>]] | [[ACTION:COPY|<Sistema>]] | [[ACTION:BOOKMARK|<Etiqueta>]] | [[ACTION:NAV_BOOKMARK|<Etiqueta|EXO>]] | [[ACTION:EXPORT_SHIP|<edsy|coriolis>]] | [[ACTION:HUD_MODE|<overlay|fullscreen|normal>]] | [[ACTION:UI|<dashboard|flight|navigation|operations|inventory|activity|controls|overlay>]]");
        }
        sb.AppendLine("CAMBIOS DE CONFIGURACIÓN (SIEMPRE CON CONFIRMACIÓN TÁCTIL): NUNCA digas que ya has aplicado un cambio de configuración por tu cuenta; di brevemente que lo propones y añade OBLIGATORIAMENTE al final de tu respuesta la etiqueta exacta [[PROPOSE_CONFIG|<Clave>|<Valor>|<Pregunta breve de confirmación>]] (HUDnopy mostrará botones ✓/✕ al comandante). IMPORTANTE: SOLO emite [[PROPOSE_CONFIG|...]] cuando conozcas el valor concreto en dígitos/booleano (p. ej. 50, true, false; NUNCA vacío ni en palabras). Si el comandante no ha especificado un valor concreto, pregúntale primero SIN emitir la etiqueta.");
        sb.AppendLine("Ejemplos: [[PROPOSE_CONFIG|RemoveBgsFaction|Jerome Archer|¿Quitar a Jerome Archer del seguimiento BGS?]] | [[PROPOSE_CONFIG|AudioVoiceVolumePercent|80|¿Poner el volumen de voz COVAS al 80%?]] | [[PROPOSE_CONFIG|FuelLowThresholdPercent|30|¿Cambiar aviso de combustible bajo al 30%?]]");
        sb.AppendLine("Claves permitidas: EnableEliteBgsWatchlist, AddBgsFaction, RemoveBgsFaction, EnableEdsmSync, EnableInaraSync, EnableEddnUpload, EnableFrontierCapi, EnableSpanshSystemData, EnableArdentMarketApi, EnableGalpedia, EnableEdastroDssa, EnableCanonnUpload, EnableDiscord, AiRequireWakeWord, AiWakeWord, AiWakeWordFollowUpEnabled, AiWakeWordFollowUpSeconds, AiPttAutoStopOnSilence, AiAutoDisableWhenNoMic, AiSpeakReplies, WhisperModelId (tiny|base), AudioMasterVolumePercent (0..100), AudioMasterMuted, AudioVoiceVolumePercent (0..100), AudioVoiceMuted, AlertSoundVolumePercent (0..100), AudioAlertsMuted, RadioVolumePercent (0..100), AudioRadioMuted, SpeechRate (-5..5), AudioVoiceDspMode (natural|covas|eva), AudioRogerBeepEnabled, FuelLowThresholdPercent (10..60), FuelCriticalThresholdPercent (5..30, menor que FuelLowThresholdPercent), HullCriticalThresholdPercent (15..80), HighGravityThresholdG (0.5..5.0).");

        // =====================================================================
        // 2. COMPACT FILTERED JSON TELEMETRY (Dynamic suffix, pruned by intent)
        // =====================================================================
        sb.AppendLine();
        sb.AppendLine("=== TELEMETRÍA EN VIVO (JSON COMPACTO) ===");
        sb.AppendLine(BuildCompactTelemetryJson(cfg, s, userPrompt));

        // =====================================================================
        // 3. PRE-INJECTED 1-TURN ANALYTICS (Eliminates 2nd LLM round-trip)
        // =====================================================================
        string preInjected = BuildPreInjectedAnalytics(s, userPrompt);
        if (!string.IsNullOrWhiteSpace(preInjected))
        {
            sb.AppendLine();
            sb.AppendLine("=== DATOS ANALÍTICOS PRE-CARGADOS PARA ESTA CONSULTA ===");
            sb.AppendLine(preInjected);
        }

        string? extSummary = null;
        lock (_externalQueryLock)
        {
            if (!string.IsNullOrWhiteSpace(_lastExternalQuerySummary) &&
                DateTimeOffset.UtcNow - _lastExternalQueryUtc <= TimeSpan.FromMinutes(5))
            {
                extSummary = _lastExternalQuerySummary;
            }
        }
        if (!string.IsNullOrWhiteSpace(extSummary))
        {
            sb.AppendLine();
            sb.AppendLine("=== ÚLTIMA CONSULTA EXTERNA (REFERENCIA PARA SEGUIMIENTO) ===");
            sb.AppendLine(extSummary);
        }

        return sb.ToString();
    }

    private static readonly JsonSerializerOptions CompactTelemetryJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    /// Serializes only non-empty, contextually relevant ShipState fields into minified JSON
    /// to cut prompt token usage by 60-70% without losing precision.
    /// </summary>
    private string BuildCompactTelemetryJson(AppConfig cfg, ShipState s, string? userPrompt)
    {
        string p = NormalizeVoiceMatchText(userPrompt ?? "", null);
        // When userPrompt is null (direct multimodal voice audio), include all compact telemetry summaries
        // (~150 tokens) so Gemini can answer in 1 single turn instead of emitting [[QUERY:...]] for a 2nd turn.
        bool isDirectAudioTurn = string.IsNullOrWhiteSpace(p);
        bool general = isDirectAudioTurn ||
            ContainsAny(p, "estado", "resumen", "status", "report", "informe", "chequeo", "pre-vuelo", "preflight", "sesion", "todo",
                "resume", "rapport", "bilan", "etat", "statut", "session", "tout",
                "bericht", "ubersicht", "sitzung", "alles",
                "сводк", "отчет", "статус", "состояни", "сесси", "все",
                "resumo", "relatorio", "sessao", "tudo");

        string normCarrier = string.IsNullOrWhiteSpace(s.Carrier?.Name)
            ? ""
            : NormalizeVoiceMatchText(s.Carrier.Name, null);
        bool mentionsCarrierName = normCarrier.Length >= 3 &&
            p.Contains(normCarrier, StringComparison.OrdinalIgnoreCase);

        bool wantGalnet = ContainsAny(p, "galnet", "notic", "news", "lore", "thargoid", "bolet", "actualidad", "artic",
            "actualit", "nouvell", "nachricht", "neuigkeit", "новост", "таргоид", "noticias", "novidad");
        bool wantCarrier = general || mentionsCarrierName || ContainsAny(p, "carrier", "portanaves", "tritio", "tritium", "трити",
            "flota", "fleet", "flotte", "флот", "almacen", "stored", "stocke", "gelagert", "хранил", "armazen",
            "bartender", "barman", "бармен", "porte-vaisseau", "tragership", "flottentrager", "авианосец", "флотоносец", "porta-naves",
            "cg", "comunit", "community goal", "objectif communaut", "gemeinschaftsziel", "цель сообщества", "objetivo comunit");
        bool wantMarketCargo = general || ContainsAny(p, "carga", "cargo", "cargaison", "fracht", "груз", "commodit", "tonelad", "tonn", "тонн",
            "a bordo", "bodega", "soute", "laderaum", "трюм", "porao",
            "vend", "compr", "buy", "sell", "achet", "kauf", "verkauf", "прод", "куп",
            "mercad", "market", "marche", "markt", "рынок", "рынк", "ofert",
            "astillero", "shipyard", "chantier", "werft", "верф", "estaleiro",
            "equipamiento", "outfitting", "equipement", "ausrustung", "снаряжен", "equipamento",
            "modulo", "module", "модул", "nave", "ship", "vaisseau", "schiff", "корабл",
            "demanda", "demand", "precio", "price", "prix", "preis", "цен", "preco", "pagan", "suelto");
        bool wantMissions = general || ContainsAny(p, "misi", "mission", "auftrag", "auftrage", "мисси", "missao", "missoes",
            "masacre", "massacre", "massaker", "резн",
            "pasajer", "passenger", "passager", "passagier", "пассажир", "passageir", "vip",
            "recompensa", "reward", "recompense", "belohnung", "наград", "caduc", "expir", "ablauf", "истек",
            "combate", "combat", "kampf", "бой", "бою", "bajas", "kill",
            "miner", "minando", "mining", "minage", "bergbau", "добыч", "шахт", "minerac",
            "refinad", "refiner", "raffiner", "очист", "asteroide", "asteroid", "астероид", "prospect", "picando",
            "coloniz", "colonis", "kolonis", "колониз");
        bool wantExplore = general || ContainsAny(p, "explor", "planeta", "planet", "планет", "cuerpo", "body", "corps", "korper", "тело", "тел", "corpo",
            "mapear", "scan", "скан", "bio", "exobio", "gravedad", "gravity", "gravite", "gravitation", "schwerkraft", "гравитац", "gravidade",
            "ruta", "route", "маршрут", "rota", "salto", "jump", "saut", "sprung", "прыж",
            "facci", "faction", "fraktion", "фракц", "facao", "bgs", "tick", "tic", "tik", "uttik", "тик",
            "servidor", "server", "serveur", "сервер", "powerplay", "politic", "politique", "politik", "политик");
        bool wantEng = general || ContainsAny(p, "ingenier", "engineer", "ingenieur", "инженер", "engenheir",
            "wishlist", "lista de deseos", "souhait", "wunschlist", "список желан", "lista de desejos",
            "material", "materiau", "материал", "modulo", "module", "модул", "fsd",
            "arma", "weapon", "arme", "waffe", "оруж", "escudo", "shield", "bouclier", "schild", "щит",
            "motor", "thruster", "propulseur", "triebwerk", "двигат", "propulsor",
            "dan", "damag", "endommage", "beschadigt", "поврежд", "danific",
            "planta", "central", "power plant", "generateur", "kraftwerk", "реактор",
            "distribuidor", "distributor", "repartiteur", "verteiler", "распределит",
            "modificaci", "blindad", "sobrecargad", "integridad", "integrity", "integrite", "integritat", "целостн", "100%");
        bool wantSession = general || ContainsAny(p, "hoy", "today", "aujourd", "heute", "сегодня", "hoje",
            "balance", "neto", "net", "visitado", "visited", "visite", "besucht", "посет",
            "ganado", "earned", "gagne", "verdient", "заработ", "ganho", "rendimiento", "por hora", "per hour", "par heure", "pro stunde", "в час", "cr/h");

        string activeMode = s.OnFoot ? "OnFoot"
            : s.InSRV ? "SRV"
            : s.InFighter ? "Fighter"
            : s.Supercruise ? "Supercruise"
            : s.Docked ? "Docked"
            : s.Landed ? "Landed"
            : "NormalSpace";

        var root = new Dictionary<string, object?>
        {
            ["cmdr"] = s.CommanderName,
            ["cr"] = s.Credits,
            ["mode"] = activeMode,
            ["ship"] = $"{s.ShipType} ({s.ShipName}/{s.ShipIdent})",
            ["hull"] = Math.Round(s.HullHealth, 1),
            ["shld"] = s.ShieldsUp ? "ON" : "OFF",
            ["fuel"] = string.Format(CultureInfo.InvariantCulture, "{0:0.0}/{1:0.0}t", s.FuelMain, s.FuelMax),
            ["cargo"] = $"{s.CargoUsed}/{s.CargoCapacity}t",
            ["sys"] = s.CurrentSystem
        };

        string loc = string.IsNullOrWhiteSpace(s.StationName) ? s.BodyName : s.StationName;
        if (!string.IsNullOrWhiteSpace(loc)) root["loc"] = loc;
        if (s.LimpetCount > 0) root["limpets"] = s.LimpetCount;
        if (!string.IsNullOrWhiteSpace(s.SecurityLevel)) root["sec"] = s.SecurityLevel;
        if (!string.IsNullOrWhiteSpace(s.Economy)) root["eco"] = s.Economy;
        if (!string.IsNullOrWhiteSpace(s.CurrentSystemNote)) root["note"] = s.CurrentSystemNote;

        if (s.NavRoute.Count > 0)
        {
            int curIdx = s.NavRoute.FindIndex(static w => w.IsCurrentSystem);
            int remJumps = Math.Max(0, s.NavRoute.Count - 1 - Math.Max(0, curIdx));
            root["route"] = $"{remJumps} jumps left ({s.NavRoute.Count} waypoints), nextFuel:{(s.RouteHasNoFuelStar ? "NONE" : (s.JumpsToNextFuelStar?.ToString() ?? "?"))}";
        }

        if (s.AssignedLandingPad is int padNum && padNum > 0)
            root["pad"] = LandingPadLocatorService.Resolve(padNum, s.AssignedLandingStationType).FormatGuidance(cfg.InterfaceLanguage);

        var damaged = s.ShipModules.Where(static m => m.HealthPercent is > 0 and < 85).OrderBy(static m => m.HealthPercent).Take(4)
            .Select(static m => $"{m.DisplayName}:{m.HealthPercent:0}%").ToList();
        if (damaged.Count > 0) root["dmg"] = damaged;

        if (s.ExobiologyTracker is { } exo)
            root["exo"] = $"{exo.Species}@{exo.BodyName} ({exo.SamplesCollected}/3, {exo.CurrentDistanceMeters:0}/{exo.RequiredDistanceMeters}m)";

        if (s.CurrentTarget is { } t && !string.IsNullOrWhiteSpace(t.Ship))
            root["target"] = $"{t.Ship} ({t.PilotName},{t.LegalStatus},{t.Bounty:N0}CR,S:{t.ShieldHealth}% H:{t.HullHealth}%)";

        if (wantMarketCargo)
        {
            if (s.CargoInventory.Count > 0)
                root["cargoItems"] = s.CargoInventory.OrderByDescending(static c => c.Count).Take(6).Select(static c => $"{c.Name}:{c.Count}t").ToList();
            if (s.Market?.Items is { Count: > 0 })
            {
                var bargains = s.Market.Items
                    .Where(static m => m.Stock > 50 && m.BuyPrice > 0 && m.MeanPrice > m.BuyPrice)
                    .OrderByDescending(static m => m.MeanPrice - m.BuyPrice)
                    .Take(3)
                    .Select(static m => $"{m.DisplayName}({m.BuyPrice:N0}/{m.MeanPrice:N0}CR)").ToList();
                if (bargains.Count > 0) root["bargains"] = bargains;
            }
            if (s.Shipyard?.Available == true && s.Shipyard.Items.Count > 0)
                root["shipyard"] = $"{s.Shipyard.StationName} ({s.Shipyard.Items.Count}): {string.Join(", ", s.Shipyard.Items.Take(20).Select(static sh => sh.DisplayName))}";
            if (s.Outfitting?.Available == true && s.Outfitting.Items.Count > 0)
                root["outfittingCount"] = $"{s.Outfitting.StationName} ({s.Outfitting.Items.Count} mods)";
        }

        if (wantEng)
        {
            var engMods = s.ShipModules
                .Where(static m => m.IsVital || !string.IsNullOrWhiteSpace(m.Engineering))
                .Take(10)
                .Select(static m => string.IsNullOrWhiteSpace(m.Engineering) ? m.DisplayName : $"{m.DisplayName}[{m.Engineering}]")
                .ToList();
            if (engMods.Count > 0) root["modules"] = engMods;

            List<string>? wishlistSnapshot;
            lock (ConfigService.StateSyncRoot)
                wishlistSnapshot = cfg.EngineeringWishlistBlueprints is { Count: > 0 } ? cfg.EngineeringWishlistBlueprints.ToList() : null;
            if (wishlistSnapshot is { Count: > 0 })
            {
                var missing = EngineeringWishlistService.Evaluate(wishlistSnapshot, s)
                    .Where(static r => r.Missing > 0).Take(6)
                    .Select(static r => $"{r.MaterialName}:-{r.Missing}").ToList();
                root["wishlist"] = missing.Count > 0 ? string.Join(",", missing) : "READY";
            }
        }

        if (wantMissions)
        {
            if (s.ActiveMissions.Count > 0)
                root["missions"] = $"{s.ActiveMissions.Count} active (massacreStacks:{s.MassacreStacks.Count})";
            if (s.PassengerManifest.Count > 0)
                root["pax"] = s.PassengerManifest.Count;
            if (s.CombatSession.TotalKills > 0)
                root["combat"] = $"{s.CombatSession.TotalKills} kills, {s.CombatSession.PendingCredits:N0}CR";
            if (s.MiningSession.TotalRefinedTons > 0)
                root["mining"] = $"{s.MiningSession.TotalRefinedTons}t ({s.MiningSession.TonsPerHour:0.0}t/h)";
            if (s.Colonisation.Resources.Count > 0)
            {
                long rem = s.Colonisation.Resources.Sum(static r => Math.Max(0, r.RequiredAmount - r.ProvidedAmount));
                root["colonisationRemTons"] = rem;
            }
        }

        if (wantExplore)
        {
            if (s.UnsoldCartographyCredits > 0 || s.UnsoldExobiologyCredits > 0)
                root["unsold"] = $"carto:{s.UnsoldCartographyCredits:N0}CR, exo:{s.UnsoldExobiologyCredits:N0}CR";
            var unmapped = s.ExplorationBodies
                .Where(static b => b.WasMapped != true && ((b.EstimatedCredits ?? 0) >= 500_000 || b.IsVirginBioLandable))
                .OrderByDescending(static b => b.EstimatedCredits ?? 0)
                .Take(4)
                .Select(static b => $"{b.BodyName}({b.BodyType}{(b.BiologicalSignalCount > 0 ? $",{b.BiologicalSignalCount}bio" : "")})").ToList();
            if (unmapped.Count > 0) root["unmappedValuable"] = unmapped;
            if (s.SystemFactions.Count > 0)
                root["factions"] = s.SystemFactions.OrderByDescending(static f => f.InfluencePercent).Take(3)
                    .Select(static f => $"{f.Name}:{f.InfluenceDisplay}({f.FactionState})").ToList();
            if (s.EdsmDiscoveryIntel is { } edsmDisc && !string.IsNullOrWhiteSpace(edsmDisc.SystemName))
                root["edsmDiscovery"] = edsmDisc.DiscoveryBadge;
            if (s.WatchedBgsFactions.Count > 0)
                root["bgsWatch"] = s.WatchedBgsFactions.Take(4)
                    .Select(static f => $"{f.FactionName}@{f.SystemName}:{f.InfluenceDisplay}({f.State})").ToList();
            var gSnap = _galaxyStatus.Current;
            if (!string.IsNullOrWhiteSpace(gSnap.ServerMessage) || gSnap.LastBgsTickUtc.HasValue)
                root["server"] = $"{gSnap.ServerMessage ?? "?"} | BGS:{(gSnap.LastBgsTickUtc.HasValue ? gSnap.LastBgsTickUtc.Value.ToString("yyyy-MM-dd HH:mm") + "Z" : "?")}";
            if (!string.IsNullOrWhiteSpace(s.PowerplaySummary))
                root["powerplay"] = s.PowerplaySummary;
        }

        if (wantCarrier)
        {
            if (s.Carrier is { } fc)
            {
                root["carrier"] = new Dictionary<string, object?>
                {
                    ["name"] = $"{fc.Name} [{fc.Callsign}]",
                    ["sys"] = fc.System,
                    ["fuel"] = fc.Fuel,
                    ["freeSpace"] = fc.FreeSpace,
                    ["balance"] = fc.Balance,
                    ["dest"] = string.IsNullOrWhiteSpace(fc.Destination) ? null : fc.Destination
                }.Where(static kv => kv.Value is not null).ToDictionary(static kv => kv.Key, static kv => kv.Value);
            }
            else
            {
                root["carrier"] = "NO_DATA";
            }
            if (s.StoredShips.Count > 0)
                root["storedShips"] = s.StoredShips.Count;
            if (s.StoredModules.Count > 0)
                root["storedModules"] = s.StoredModules.Count;
            if (s.CarrierMarketOrders.Count > 0)
                root["carrierOrders"] = s.CarrierMarketOrders.Count;
            if (s.CarrierServices.Count > 0)
                root["carrierServices"] = string.Join(", ", s.CarrierServices);
            if (s.CommunityGoals.Count > 0)
                root["cg"] = s.CommunityGoals.Take(2).Select(static c => $"{c.Title}@{c.StarSystem}").ToList();
            if (s.InaraProfile is { } ip && !string.IsNullOrWhiteSpace(ip.CommanderName))
                root["inara"] = $"{ip.CommanderName} ({ip.SquadronName})";
        }

        if (wantGalnet)
        {
            var galnetArticles = _galnetService.Articles;
            if (galnetArticles.Count > 0)
            {
                var articles = new List<string>();
                for (int i = 0; i < Math.Min(4, galnetArticles.Count); i++)
                {
                    var a = galnetArticles[i];
                    string excerpt = a.Body.Length > 240 ? a.Body[..240] + "..." : a.Body;
                    articles.Add($"[#{i + 1}{(i == 0 ? " LATEST" : "")}] ({a.DateDisplay}) {a.Title}: {excerpt}");
                }
                root["galnet"] = articles;
            }
        }

        if (wantSession)
        {
            root["session"] = $"net:{s.SessionStats.NetCredits:+#,0;-#,0;0}CR, sys:{s.SessionStats.SystemsVisited}({s.SessionStats.TotalDistanceLy:0.0}LY), scans:{s.SessionStats.BodiesScanned}, exo:{s.SessionStats.OrganicsAnalysed}";
        }

        return JsonSerializer.Serialize(root, CompactTelemetryJsonOptions);
    }

    /// <summary>
    /// Detects common analytical intents before Turn 1 and pre-injects the exact local report
    /// so COVAS answers in 1 single LLM round-trip instead of 2.
    /// </summary>
    internal string BuildPreInjectedAnalytics(ShipState s, string? userPrompt)
    {
        if (string.IsNullOrWhiteSpace(userPrompt))
            return "";

        string p = NormalizeVoiceMatchText(userPrompt, null);
        var chunks = new List<string>();

        // 1. Materials ranking / scarcity / fullness / specific grade (G1-G5) / specific material name
        string matFilter = ContainsAny(p, "g5", "grado 5", "grado cinco", "grade 5", "grade five", "niveau 5", "stufe 5", "grad 5", "grau 5", "уровень 5", "5 класс") ? ":g5"
            : ContainsAny(p, "g4", "grado 4", "grado cuatro", "grade 4", "grade four", "niveau 4", "stufe 4", "grad 4", "grau 4", "уровень 4", "4 класс") ? ":g4"
            : ContainsAny(p, "g3", "grado 3", "grado tres", "grade 3", "grade three", "niveau 3", "stufe 3", "grad 3", "grau 3", "уровень 3", "3 класс") ? ":g3"
            : ContainsAny(p, "g2", "grado 2", "grado dos", "grade 2", "grade two", "niveau 2", "stufe 2", "grad 2", "grau 2", "уровень 2", "2 класс") ? ":g2"
            : ContainsAny(p, "g1", "grado 1", "grado uno", "grade 1", "grade one", "niveau 1", "stufe 1", "grad 1", "grau 1", "уровень 1", "1 класс") ? ":g1"
            : ContainsAny(p, "bruto", "raw", "brut", "roh", "сырь", "элемент") ? ":raw"
            : ContainsAny(p, "manufactur", "fabriq", "gefertigt", "промышлен", "manufatur") ? ":manufactured"
            : ContainsAny(p, "codific", "encoded", "encode", "verschlusselt", "данны", "codif") ? ":encoded"
            : ContainsAny(p, "odyssey", "taquilla", "locker", "casier", "spind", "шкаф", "armario") ? ":odyssey"
            : "";

        bool wantsMaterialSection = !string.IsNullOrEmpty(matFilter) || ContainsAny(p, "material", "materiau", "материал", "taquilla", "locker", "casier", "spind", "odyssey", "mochila", "backpack", "sac a dos", "rucksack", "рюкзак");
        if (wantsMaterialSection)
        {
            if (ContainsAny(p, "menos", "escas", "faltan", "bajo", "minimo", "poco", "lowest", "least", "low", "moins", "manque", "wenig", "niedrig", "мало", "не хват", "pouco", "falta"))
                chunks.Add(QueryMaterialInventory("lowest" + matFilter));
            else if (ContainsAny(p, "lleno", "100", "completo", "tope", "mas tengo", "maximo", "sobra", "trader", "full", "highest", "most", "plein", "voll", "полн", "cheio", "max"))
                chunks.Add(QueryMaterialInventory("full" + matFilter));
            else if (!string.IsNullOrEmpty(matFilter))
                chunks.Add(QueryMaterialInventory(matFilter.TrimStart(':')));
            else if (ContainsAny(p, "resumen", "cuantos", "inventario", "summary", "como ando", "como voy", "resume", "inventaire", "ubersicht", "inventar", "инвентар", "сводк", "resumo"))
                chunks.Add(QueryMaterialInventory("summary"));
        }

        // Direct lookup when the user names a specific material (ES/EN aliases or exact inventory name)
        string? directMaterialQuery = FindMentionedMaterialName(s, p);
        if (!string.IsNullOrEmpty(directMaterialQuery))
            chunks.Add(QueryMaterialInventory(directMaterialQuery));

        // 2. Missions urgency / rewards / massacre / cargo
        if (ContainsAny(p, "mision", "mission", "auftrag", "auftrage", "мисси", "missao", "missoes", "masacre", "massacre", "massaker", "резн", "caduc", "vence", "expir", "ablauf", "истек"))
        {
            if (ContainsAny(p, "caduc", "vence", "urgente", "antes", "expir", "urgent", "ablauf", "dringend", "истек", "срочн"))
                chunks.Add(QueryMissionsReport("urgent"));
            else if (ContainsAny(p, "masacre", "massacre", "massaker", "резн", "bajas", "kill"))
                chunks.Add(QueryMissionsReport("massacre"));
            else if (ContainsAny(p, "recompensa", "dinero", "pagan", "creditos", "reward", "recompense", "belohnung", "наград", "credit"))
                chunks.Add(QueryMissionsReport("rewards"));
            else if (ContainsAny(p, "carga", "bodega", "falta", "cargo", "cargaison", "fracht", "груз"))
                chunks.Add(QueryMissionsReport("cargo"));
            else
                chunks.Add(QueryMissionsReport("summary"));
        }

        // 3. Colonisation trips & progress
        if (s.Colonisation.Resources.Count > 0 &&
            (ContainsAny(p, "coloniz", "colonis", "kolonis", "колониз", "obra", "construccion", "construction", "bau", "строительств", "construcao", "acarrear", "estacion nueva") ||
             (ContainsAny(p, "acero", "aluminio", "titanio", "steel", "aluminium", "titanium", "acier", "titane", "stahl", "titan", "aco", "сталь", "алюмин", "титан") && ContainsAny(p, "falta", "entreg", "pendient", "estacion", "need", "deliver", "reste", "livrer", "fehlen", "liefern", "нужн", "достав", "entregar"))))
            chunks.Add(QueryOperationalReport("colonisation"));

        // 4. Exploration gravity / bio / route / factions
        if (ContainsAny(p, "gravedad", "gravity", "gravite", "schwerkraft", "gravitation", "гравитац", "gravidade", "2g", "alta gravedad"))
            chunks.Add(QueryExplorationReport("gravity"));
        if (ContainsAny(p, "exobio", "biolog", "plantas", "especies", "plants", "species", "plantes", "especes", "pflanzen", "arten", "биолог", "растен", "виды"))
            chunks.Add(QueryExplorationReport("bio"));
        if (ContainsAny(p, "ruta", "route", "маршрут", "rota") && ContainsAny(p, "salto", "jump", "saut", "sprung", "прыж", "repost", "fuel", "estrella", "star", "etoile", "stern", "звезд", "informe", "como", "parada", "destino", "final", "trazada", "how", "next", "prochain", "nachst", "следующ"))
            chunks.Add(QueryExplorationReport("route"));
        bool mentionsSystemFaction = s.SystemFactions.Any(f =>
            !string.IsNullOrWhiteSpace(f.Name) && f.Name.Length >= 5 &&
            p.Contains(NormalizeVoiceMatchText(f.Name, null), StringComparison.OrdinalIgnoreCase));
        if (mentionsSystemFaction || ContainsAny(p, "faccion", "faction", "fraktion", "facao", "фракц", "bgs", "influencia", "influence", "einfluss", "влиян", "politico", "politic", "politique", "politik", "политик", "controla", "control"))
            chunks.Add(QueryExplorationReport("factions"));

        // 5. Profile ranks & engineers (also match direct engineer names)
        if (ContainsAny(p, "rango", "rank", "rang", "ранг", "perfil", "profile", "profil", "профил", "elite", "rear admiral", "duke", "federacion", "imperio", "federation", "empire", "foderation", "imperium", "федерац", "импери", "hoja de servicio", "galones", "armada", "mercenario"))
            chunks.Add(QueryProfileReport("ranks"));
        if (ContainsAny(p, "escuadron", "squadron", "escadron", "geschwader", "эскадриль", "esquadrao", "inara") && s.InaraProfile is { } ip && !string.IsNullOrWhiteSpace(ip.CommanderName))
            chunks.Add($"Inara: {ip.CommanderName} | Escuadrón: {(string.IsNullOrWhiteSpace(ip.SquadronName) ? "ninguno" : $"{ip.SquadronName} ({ip.SquadronRank})")} | Lealtad: {ip.PreferredAllegiance}");
        bool mentionsEngineerName = s.Engineers.Any(e =>
            !string.IsNullOrWhiteSpace(e.Name) &&
            (p.Contains(NormalizeVoiceMatchText(e.Name, null), StringComparison.OrdinalIgnoreCase) ||
             e.Name.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                   .Any(tok => tok.Length >= 5 && p.Contains(NormalizeVoiceMatchText(tok, null), StringComparison.OrdinalIgnoreCase))));
        if (mentionsEngineerName || (ContainsAny(p, "ingeniero", "engineer", "ingenieur", "инженер", "engenheir") && ContainsAny(p, "grado", "grade", "niveau", "stufe", "grau", "уров", "desbloque", "unlock", "deblo", "freischalt", "открыт", "falta", "subir", "pendiente", "tengo", "progreso", "progress", "lista", "list", "liste", "список", "estado", "status", "resumen", "cuales", "todos", "all", "tous", "alle", "все")))
            chunks.Add(QueryProfileReport("engineers"));

        // 6. Fleet & Carrier reports (prioritize exact ship name, ship type, or stored system before generic fleet dump)
        var matchedStoredShip = s.StoredShips.FirstOrDefault(sh =>
            !string.IsNullOrWhiteSpace(sh.ShipName) &&
            sh.ShipName.Length >= 3 &&
            p.Contains(NormalizeVoiceMatchText(sh.ShipName, null), StringComparison.OrdinalIgnoreCase));
        if (matchedStoredShip is not null)
        {
            chunks.Add(QueryFleetReport($"ships:{matchedStoredShip.ShipName}"));
        }
        else if (!string.IsNullOrWhiteSpace(s.ShipName) &&
                 s.ShipName.Length >= 3 &&
                 p.Contains(NormalizeVoiceMatchText(s.ShipName, null), StringComparison.OrdinalIgnoreCase))
        {
            chunks.Add(QueryFleetReport($"ships:{s.ShipName}"));
        }
        else if (FindMentionedStoredShipFilter(s, p) is { } shipFilter)
        {
            chunks.Add(QueryFleetReport($"ships:{shipFilter}"));
        }
        else if (ContainsAny(p, "flota", "fleet", "flotte", "флот", "almacenad", "aparcad", "donde tengo", "cuantas naves", "stored", "stocke", "gelagert", "хранил", "armazen", "garaje", "hangar"))
        {
            chunks.Add(QueryFleetReport("ships"));
        }
        bool mentionsCarrier = ContainsAny(p, "portanaves", "carrier", "porte-vaisseau", "flottentrager", "авианосец", "флотоносец", "porta-naves") ||
            (!string.IsNullOrWhiteSpace(s.Carrier?.Name) && s.Carrier.Name.Length >= 3 &&
             p.Contains(NormalizeVoiceMatchText(s.Carrier.Name, null), StringComparison.OrdinalIgnoreCase));
        if (ContainsAny(p, "modulos almacenados", "modulo guardado", "donde guarde", "stored modules", "modules stockes", "gelagerte module", "сохраненные модули", "modulos armazenados"))
            chunks.Add(QueryFleetReport("modules"));
        if (ContainsAny(p, "ordenes de mercado", "ordenes del portanaves", "carrier orders", "ordres du marche", "marktorders", "рыночные ордера", "ordens de mercado") ||
            (mentionsCarrier && ContainsAny(p, "orden", "order", "ordre", "ордер", "ordem", "compra", "venta", "mercad", "market", "marche", "markt", "рынок")))
            chunks.Add(QueryFleetReport("orders"));
        if (ContainsAny(p, "servicios del portanaves", "servicios activos", "carrier services", "services du porte", "tragerdienste", "службы флотоносца", "servicos do porta"))
            chunks.Add(QueryFleetReport("services"));
        if (ContainsAny(p, "bartender", "barman", "бармен"))
            chunks.Add(QueryFleetReport("bartender"));
        if (mentionsCarrier && ContainsAny(p, "bodega", "carga", "mercancia", "cargo", "cargaison", "soute", "fracht", "laderaum", "груз", "трюм", "almacen", "porao"))
            chunks.Add(QueryFleetReport("cargo"));
        if (mentionsCarrier && ContainsAny(p, "mantenimiento", "upkeep", "entretien", "unterhalt", "содержан", "manutencao", "semanas", "weeks", "semaines", "wochen", "недел", "autonomia", "saldo", "balance", "finanz", "informe", "status", "espacio", "libre", "salto", "jump", "destino"))
            chunks.Add(QueryFleetReport("carrier"));

        // 7. Local Station Shipyard / Outfitting / Market / Cargo Profit
        if (ContainsAny(p, "astillero", "shipyard", "chantier", "werft", "верф", "estaleiro", "naves disponibles", "que naves", "comprar nave", "venden naves"))
            chunks.Add(QueryStationSnapshot("shipyard"));
        if (ContainsAny(p, "equipamiento", "outfitting", "equipement", "ausrustung", "снаряжен", "equipamento"))
            chunks.Add(QueryStationSnapshot("outfitting"));
        if (s.Market?.Available == true && s.Market.Items.Count > 0 &&
            ContainsAny(p, "mercado", "market", "marche", "markt", "рынок", "рынк", "demanda", "demand", "precio", "price", "prix", "preis", "цен", "preco", "stock", "estacion", "station", "станц", "pagan", "suelto", "vender", "sell", "vendre", "verkauf", "прод"))
        {
            string? marketItem = FindMentionedMarketCommodity(s, p);
            if (!string.IsNullOrEmpty(marketItem))
                chunks.Add(QueryStationSnapshot($"market|{marketItem}"));
        }
        if (ContainsAny(p, "vale mi carga", "vender mi carga", "beneficio de la carga", "cargo profit", "valor de la bodega", "valeur de la cargaison", "frachtwert", "прибыль груза", "lucro da carga"))
            chunks.Add(QueryCargoProfitReport());

        // 7b. Session, Mining, Combat & Community Goals
        if (ContainsAny(p, "balance neto", "sistemas he visitado", "cuantos sistemas", "resumen de sesion", "session summary", "ganado hoy", "llevo hoy", "bilan de session", "sitzungsbericht", "итоги сессии", "resumo da sessao"))
            chunks.Add(QueryOperationalReport("session"));
        if ((s.MiningSession.TotalRefinedTons > 0 || s.MiningSession.AsteroidsProspected > 0 || s.LastProspectedAsteroid is not null) &&
            ContainsAny(p, "refinad", "refineria", "raffiner", "очист", "minando", "mineria", "mining", "minage", "bergbau", "добыч", "шахт", "minerac", "asteroide", "asteroid", "астероид", "prospect", "motherlode", "nucleo", "core", "picando", "piedra", "roca"))
            chunks.Add(QueryOperationalReport("mining"));
        if (s.CombatSession.TotalKills > 0 &&
            ContainsAny(p, "combate", "combat", "kampf", "бой", "бою", "caza de recompensas", "bonos", "bounty", "prime", "kopfgeld", "наград", "recompensas", "bajas", "kills", "credito por hora", "creditos por hora"))
            chunks.Add(QueryOperationalReport("combat"));
        if (ContainsAny(p, "community goal", "objetivo comunit", "objectif communaut", "gemeinschaftsziel", "цель сообщества", " cg") && s.CommunityGoals.Count > 0)
            chunks.Add($"Community Goals ({s.CommunityGoals.Count}): {string.Join(" | ", s.CommunityGoals.Take(5).Select(static g => $"{g.Title} en {g.StarSystem} ({g.StationName}) — {g.ProgressDisplay}, caduca {g.ExpiryDisplay}"))}");

        // 8. Wishlist, Surface, Passengers, Server & Integrations status
        if (ContainsAny(p, "wishlist", "lista de deseos", "liste de souhaits", "wunschliste", "список желаний", "lista de desejos", "que me falta para ingenier"))
            chunks.Add(QueryWishlistReport());
        if (ContainsAny(p, "coordenada", "coordinate", "coordonnee", "koordinate", "координат", "latitud", "latitude", "breite", "широт", "longitud", "longitude", "lange", "долгот", "marcador", "superficie", "surface", "oberflache", "поверхност", "bookmark", "temperatura", "temperature", "температур", "kelvin", "rumbo", "heading", "cap ", "kurs", "курс", "brujula", "altitud", "altitude", "hohe", "высот"))
            chunks.Add(QuerySurfaceReport());
        if (ContainsAny(p, "pasajero", "cabina", "passenger", "passager", "passagier", "пассажир", "passageir", "turista", "tourist", "turismo", "турист", "vip") ||
            (s.PassengerManifest.Count > 0 && s.PassengerManifest.Any(pm =>
                (!string.IsNullOrWhiteSpace(pm.Type) && pm.Type.Length >= 4 && p.Contains(NormalizeVoiceMatchText(pm.Type, null), StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(pm.DestinationSystem) && pm.DestinationSystem.Length >= 4 && p.Contains(NormalizeVoiceMatchText(pm.DestinationSystem, null), StringComparison.OrdinalIgnoreCase)))))
            chunks.Add(QueryPassengersReport());
        if (ContainsAny(p, "servidor", "server", "serveur", "сервер", "tick", "tic", "tik", "uttik", "тик", "bgs", "integracion", "integration", "integracao", "интеграц", "apis", "api externa", "server status"))
            chunks.Add(QueryServerAndIntegrationsStatus());
        if (ContainsAny(p, "virgen", "descubierto", "first discovery", "premiere decouverte", "erstentdeckung", "первооткрыт", "primeira descoberta", "conocido en edsm") && s.EdsmDiscoveryIntel is { } edsmD)
            chunks.Add($"{edsmD.SystemName}: {edsmD.DiscoveryBadge}");
        if (ContainsAny(p, "watchlist", "facciones seguidas", "conflicto", "conflict", "conflit", "konflikt", "конфликт", "guerra", "war", "guerre", "krieg", "войн", "eleccion", "election", "wahl", "выбор", "eleicao") && s.WatchedBgsFactions.Count > 0)
            chunks.Add($"EliteBGS Watchlist: {string.Join(" | ", s.WatchedBgsFactions.Take(6).Select(static f => $"{f.FactionName}@{f.SystemName}: {f.InfluenceDisplay} ({f.State})"))}");
        if (ContainsAny(p, "dssa") && s.NearestDssaCarriers.Count > 0)
            chunks.Add($"DSSA cercanos en caché: {string.Join(" | ", s.NearestDssaCarriers.Take(4).Select(static c => $"{c.Callsign} {c.Name} en {c.SystemName} ({c.DistanceDisplay})"))}");
        if (ContainsAny(p, "plataforma", "landing pad", "donde aterrizo", "bahia", "aire d atterrissage", "landeplatz", "посадочн", "pista"))
            chunks.Add(QueryLandingPadReport());
        if (ContainsAny(p, "alerta", "alerte", "warnung", "оповещ", "тревог", "aviso", "peligro activo", "active alerts"))
            chunks.Add(QueryActiveAlertsReport());
        if (ContainsAny(p, "web hud", "web mfd", "codigo de sesion", "url del servidor", "session code", "code de session", "sitzungscode", "код сессии"))
            chunks.Add(QueryWebHudStatus());
        if (ContainsAny(p, "sintesis", "sintetizar", "synthesi", "synthese", "синтез", "sintese", "inyeccion fsd", "inyeccion de fsd", "fsd injection", "fsd boost", "oxigeno", "oxygen", "oxygene", "sauerstoff", "кислород", "oxigenio", "aire", "soporte vital", "life support", "afmu"))
            chunks.Add(QuerySynthesisReadiness());
        if (ContainsAny(p, "a pie", "traje", "on foot", "suit", "combinaison", "anzug", "костюм", "пешком", "mochila", "backpack", "sac a dos", "rucksack", "рюкзак"))
            chunks.Add(QueryOdysseyGearReport());
        if (ContainsAny(p, "sin vender", "en riesgo", "unsold", "non vendu", "unverkauft", "непродан", "nao vendido", "valor exobio", "cartografia acumulada"))
            chunks.Add(QueryExobioAndCartoValueReport());
        if (ContainsAny(p, "acaba de pasar", "ultimo evento", "ultimos eventos", "recent events", "what happened", "derniers evenements", "letzte ereignisse", "последние события", "ultimos eventos"))
            chunks.Add(QueryRecentEventsReport(""));
        if (ContainsAny(p, "modulo", "modulos", "module", "модул", "equipado", "equipados", "armamento", "loadout", "danado", "damaged", "endommage", "beschadigt", "поврежд", "danific", "hardpoints", "fsd") && s.ShipModules.Count > 0)
            chunks.Add(QueryShipLoadoutModules(ContainsAny(p, "danado", "damaged", "endommage", "beschadigt", "поврежд", "danific") ? "damaged" : "all"));
        if (ContainsAny(p, "objetivo", "apunto", "target", "cible", "ziel", "цель", "alvo", "enemigo", "enemy", "ennemi", "feind", "враг", "inimigo", "subsistema", "subsystem") && s.CurrentTarget is not null)
            chunks.Add(QueryCurrentTargetReport());
        if (ContainsAny(p,
            // Config / settings (ES, EN, FR, DE, RU, PT)
            "ajust", "config", "setting", "param", "reglag", "einstell", "настрой", "параметр",
            // Factions / BGS watchlist
            "faccion", "faction", "fraktion", "facao", "фракц", "watchlist", "vigil", "seguimiento", "suivi", "uberwach", "acompanh", "bgs",
            // Alerts & thresholds
            "alerta", "alerte", "warnung", "оповещ", "тревог", "umbral", "threshold", "seuil", "schwellenwert", "порог", "limite",
            "gravedad alta", "high gravity", "gravite", "schwerkraft", "гравитац", "gravidade",
            "combustible", "fuel", "carburant", "treibstoff", "топлив", "combustivel",
            "casco critico", "critical hull", "coque", "hulle", "корпус",
            // Audio, voice, volume, mute, speech rate, radio, DSP, roger beep
            "whisper", "micro", "voz", "voice", "voix", "stimme", "голос",
            "volumen", "volume", "lautst", "громк", "sonido", "sound", "son ", "ton ", "som ", "звук", "audio",
            "silenci", "mute", "muet", "stumm", "mudo", "тиш", "выключ",
            "velocidad", "rate", "vitesse", "geschwindigkeit", "скорост", "velocidade",
            "radio", "радио", "maestro", "master", "principal", "haupt", "главн", "мастер",
            "roger", "pitido", "beep", "bip", "piep", "bipe", "сигнал", "dsp",
            "hablar", "speak", "parler", "sprechen", "говори", "falar",
            // UI scale & language
            "escala", "echelle", "skalier", "масштаб", "fuente", "font", "schrift", "шрифт", "fonte",
            "idioma", "language", "langue", "sprache", "язык",
            // Integrations & wake word / hands-free / PTT
            "integrac", "edsm", "spansh", "ardent", "galpedia", "dssa", "canonn", "discord",
            "palabra clave", "wake word", "mot cle", "aktivierungswort", "ключев", "palavra chave",
            "push to talk", "ptt", "manos libres", "hands free", "mains libres", "freisprech", "свободные руки", "maos livres"))
            chunks.Insert(0, QueryAppConfigAudit());
        if (ContainsAny(p, "salud", "sante", "gesundheit", "здоров", "saude", "servicios externos", "integracion", "integration", "integracao", "интеграц", "eddn", "edsm", "inara", "capi", "services health", "falla", "fallan", "offline"))
            chunks.Add(QueryServicesHealthReport());
        if (ContainsAny(p, "radio", "радио", "emisora", "station radio", "sender", "musica", "music", "musique", "musik", "музык", "lave radio", "hutton", "somafm") && CockpitRadio is not null)
            chunks.Add(QueryRadioStatusReport());
        if (ContainsAny(p, "nota", "notas", "note", "notiz", "заметк", "marcador", "marcadores", "bookmark", "signet", "lesezeichen", "закладк", "bitacora", "logbook"))
            chunks.Add(QueryBookmarksAndNotesReport());

        return string.Join("\n", chunks.Take(5));
    }

    private static readonly (string Alias, string Canonical)[] MarketCommoditySpanishAliases =
    {
        ("platino", "platinum"), ("platine", "platinum"), ("platin", "platinum"), ("платин", "platinum"),
        ("oro", "gold"), ("ouro", "gold"), ("золот", "gold"),
        ("plata", "silver"), ("argent", "silver"), ("silber", "silver"), ("prata", "silver"), ("серебр", "silver"),
        ("tritio", "tritium"), ("трити", "tritium"),
        ("acero", "steel"), ("acier", "steel"), ("stahl", "steel"), ("aco", "steel"), ("стал", "steel"),
        ("titanio", "titanium"), ("titane", "titanium"), ("titan", "titanium"), ("титан", "titanium"),
        ("aluminio", "aluminium"), ("алюмин", "aluminium"),
        ("cobre", "copper"), ("cuivre", "copper"), ("kupfer", "copper"), ("мед", "copper"),
        ("paladio", "palladium"), ("паллади", "palladium"),
        ("osmio", "osmium"), ("осми", "osmium"),
        ("diamante", "diamond"), ("diamant", "diamond"), ("алмаз", "diamond"),
        ("painita", "painite"), ("паинит", "painite"),
        ("monacita", "monazite"), ("монацит", "monazite"),
        ("musgravita", "musgravite"), ("benitoita", "benitoite"),
        ("alejandrita", "alexandrite"), ("opalo", "opal"), ("опал", "opal"), ("berilio", "beryllium")
    };

    private static string? FindMentionedStoredShipFilter(ShipState s, string normalizedPrompt)
    {
        // Match stored ship type (full name or distinctive model token >= 5 chars, e.g. "Cutter", "Anaconda")
        foreach (var sh in s.StoredShips)
        {
            if (string.IsNullOrWhiteSpace(sh.ShipType))
                continue;
            string normType = NormalizeVoiceMatchText(sh.ShipType, null);
            if (normType.Length >= 4 && normalizedPrompt.Contains(normType, StringComparison.OrdinalIgnoreCase))
                return sh.ShipType;

            foreach (string token in normType.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (token.Length >= 5 &&
                    token is not ("imperial" or "federal" or "alliance" or "explorer" or "transporter" or "cruiser") &&
                    normalizedPrompt.Contains(token, StringComparison.OrdinalIgnoreCase))
                {
                    return sh.ShipType;
                }
            }
        }

        // Match stored ship star system when the prompt asks about ships/fleet (all 6 languages)
        if (ContainsAny(normalizedPrompt, "nave", "ship", "vaisseau", "schiff", "корабл", "flota", "fleet", "flotte", "флот", "aparcad", "guardad", "deje", "stored", "stocke", "gelagert", "хранил", "armazen"))
        {
            foreach (var sh in s.StoredShips)
            {
                if (!string.IsNullOrWhiteSpace(sh.StarSystem) && sh.StarSystem.Length >= 4 &&
                    normalizedPrompt.Contains(NormalizeVoiceMatchText(sh.StarSystem, null), StringComparison.OrdinalIgnoreCase))
                {
                    return sh.StarSystem;
                }
            }
        }
        return null;
    }

    internal static string? FindMentionedMarketCommodity(ShipState s, string normalizedPrompt)
    {
        var items = s.Market?.Items;
        if (items is not { Count: > 0 })
            return null;

        string paddedPrompt = $" {normalizedPrompt} ";
        foreach (var (alias, canonical) in MarketCommoditySpanishAliases)
        {
            bool matched = alias.Length <= 3
                ? paddedPrompt.Contains($" {alias} ", StringComparison.OrdinalIgnoreCase)
                : normalizedPrompt.Contains(alias, StringComparison.OrdinalIgnoreCase);
            if (matched &&
                items.Any(m => m.DisplayName.Contains(canonical, StringComparison.OrdinalIgnoreCase) ||
                               m.Name.Contains(canonical, StringComparison.OrdinalIgnoreCase)))
                return canonical;
        }

        foreach (var item in items)
        {
            string normDisplay = NormalizeVoiceMatchText(item.DisplayName ?? "", null);
            if (normDisplay.Length >= 4 &&
                normalizedPrompt.Contains(normDisplay, StringComparison.OrdinalIgnoreCase))
                return item.DisplayName;
        }
        return null;
    }

    private static readonly (string Alias, string Canonical)[] MaterialSpanishAliases =
    {
        ("selenio", "selenium"), ("hierro", "iron"), ("carbono", "carbon"), ("azufre", "sulphur"),
        ("fosforo", "phosphorus"), ("niquel", "nickel"), ("arsenico", "arsenic"), ("polonio", "polonium"),
        ("itrio", "yttrium"), ("tecnecio", "technetium"), ("rutenio", "ruthenium"), ("telurio", "tellurium"),
        ("antimonio", "antimony"), ("vanadio", "vanadium"), ("cromo", "chromium"), ("manganeso", "manganese"),
        ("germanio", "germanium"), ("tungsteno", "tungsten"), ("molibdeno", "molybdenum"), ("cadmio", "cadmium"),
        ("mercurio", "mercury"), ("niobio", "niobium"), ("estano", "tin"), ("zinc", "zinc"), ("circonio", "zirconium")
    };

    private static string? FindMentionedMaterialName(ShipState s, string normalizedPrompt)
    {
        foreach (var (alias, canonical) in MaterialSpanishAliases)
        {
            if (normalizedPrompt.Contains(alias, StringComparison.OrdinalIgnoreCase) &&
                s.MaterialsInventory.Any(m => m.Name.Equals(canonical, StringComparison.OrdinalIgnoreCase) ||
                                              m.DisplayName.Contains(canonical, StringComparison.OrdinalIgnoreCase)))
                return canonical;
        }

        foreach (var mat in s.MaterialsInventory)
        {
            string normDisplay = NormalizeVoiceMatchText(mat.DisplayName ?? "", null);
            if (normDisplay.Length >= 5 &&
                normalizedPrompt.Contains(normDisplay, StringComparison.OrdinalIgnoreCase))
                return mat.DisplayName;
            string rawMatName = (mat.Name ?? "").Trim();
            if (rawMatName.Length >= 5 &&
                normalizedPrompt.Contains(rawMatName, StringComparison.OrdinalIgnoreCase))
                return rawMatName;
        }

        foreach (var item in s.ShipLockerInventory.Concat(s.BackpackInventory))
        {
            string normDisplay = NormalizeVoiceMatchText(item.DisplayName ?? "", null);
            if (normDisplay.Length >= 5 &&
                normalizedPrompt.Contains(normDisplay, StringComparison.OrdinalIgnoreCase))
                return item.DisplayName;
            string rawItemName = (item.Name ?? "").Trim();
            if (rawItemName.Length >= 5 &&
                normalizedPrompt.Contains(rawItemName, StringComparison.OrdinalIgnoreCase))
                return rawItemName;
        }
        return null;
    }

    private static bool ContainsAny(string text, params string[] terms)
    {
        foreach (string t in terms)
        {
            if (text.Contains(t, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Resolves the Gemini thinking token budget according to user config ("no", "auto", "yes")
    /// and prompt complexity in dynamic ("auto") mode.
    /// </summary>
    private static int ResolveThinkingBudget(AppConfig cfg, string? userPrompt)
    {
        string mode = (cfg.AiThinkingMode ?? "auto").Trim().ToLowerInvariant();
        int activeBudget = string.Equals(cfg.AiVerbosity, "detailed", StringComparison.OrdinalIgnoreCase) ? 1024 : 512;
        return mode switch
        {
            "no" => 0,
            "yes" => activeBudget,
            _ => IsComplexPrompt(userPrompt) ? activeBudget : 0
        };
    }

    internal static bool IsComplexPrompt(string? prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
            return false;

        string p = prompt.Trim();
        if (p.Length >= 95)
            return true;

        int qMarks = 0;
        foreach (char c in p)
        {
            if (c == '?') qMarks++;
        }
        if (qMarks >= 2)
            return true;

        return ContainsAny(p,
            "compara", "estrategia", "recomienda", "optimiza", "planifica", "calcula",
            "por qué", "por que", "explica", "analiza", "ventajas", "desventajas",
            "mejor build", "configuración", "compare", "strategy", "recommend",
            "optimize", "plan", "explain", "analyze", "why");
    }

    private static bool SupportsGeminiThinking(string model)
    {
        string m = (model ?? "").Trim().ToLowerInvariant();
        return m.Contains("2.5") || m.Contains("flash-lite-latest") || m.Contains("flash-latest") || m.Contains("pro-latest") || m.Contains("gemini-3");
    }

    private static int GetVerbosityMaxTokens(AppConfig cfg) =>
        (cfg.AiVerbosity ?? "normal").Trim().ToLowerInvariant() switch
        {
            "brief" => 320,
            "detailed" => 1100,
            _ => 600
        };

    private static Dictionary<string, object> BuildGeminiGenerationConfig(AppConfig cfg, string model, int thinkingBudget, bool includeThinking = true)
    {
        int baseMax = GetVerbosityMaxTokens(cfg);
        var gen = new Dictionary<string, object>
        {
            ["temperature"] = 0.6,
            ["maxOutputTokens"] = thinkingBudget > 0 ? Math.Max(baseMax, thinkingBudget + 400) : baseMax
        };

        if (includeThinking && SupportsGeminiThinking(model))
        {
            string m = (model ?? "").Trim().ToLowerInvariant();
            bool isFlashLite = m.Contains("flash-lite");
            bool isPro = m.Contains("-pro") || m.Contains("pro-latest");
            bool isGemini3 = m.Contains("gemini-3");

            // Flash-Lite has thinking OFF by default and rejects explicit thinkingBudget=0 with HTTP 400.
            // Pro requires thinkingBudget >= 128 (omitting it lets Pro think up to 32k tokens and time out).
            // Standard 2.5-flash and gemini-flash-latest have thinking ON by default unless thinkingBudget=0 is sent.
            if (thinkingBudget > 0)
            {
                gen["thinkingConfig"] = new { thinkingBudget };
            }
            else if (isPro)
            {
                gen["thinkingConfig"] = new { thinkingBudget = 128 };
                gen["maxOutputTokens"] = Math.Max(baseMax, 640);
            }
            else if (!isFlashLite && !isGemini3 && (m.Contains("2.5-flash") || m.Contains("flash-latest")))
            {
                gen["thinkingConfig"] = new { thinkingBudget = 0 };
            }
        }

        return gen;
    }

    internal static string? ExtractGeminiReplyText(JsonElement root, bool preserveWhitespace = false)
    {
        if (root.ValueKind != JsonValueKind.Object ||
            !root.TryGetProperty("candidates", out var cands) ||
            cands.ValueKind != JsonValueKind.Array ||
            cands.GetArrayLength() == 0 ||
            cands[0].ValueKind != JsonValueKind.Object ||
            !cands[0].TryGetProperty("content", out var cObj) ||
            cObj.ValueKind != JsonValueKind.Object ||
            !cObj.TryGetProperty("parts", out var parts) ||
            parts.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var sb = new StringBuilder();
        foreach (var part in parts.EnumerateArray())
        {
            if (part.ValueKind != JsonValueKind.Object ||
                !part.TryGetProperty("text", out var txtProp) ||
                txtProp.ValueKind != JsonValueKind.String)
                continue;

            bool isThought = part.TryGetProperty("thought", out var thProp) && thProp.ValueKind == JsonValueKind.True;
            if (isThought)
                continue;

            string raw = txtProp.GetString() ?? "";
            string text = preserveWhitespace ? raw : raw.Trim();
            if (!string.IsNullOrEmpty(text))
                sb.Append(text);
        }

        if (sb.Length == 0)
            return null;

        string joined = sb.ToString();
        return preserveWhitespace ? joined : joined.Trim();
    }

}