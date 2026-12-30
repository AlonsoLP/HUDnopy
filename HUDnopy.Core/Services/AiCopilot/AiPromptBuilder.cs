// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/AiCopilot/AiPromptBuilder.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Prefix-cache-friendly system prompt construction, compact JSON telemetry,
//              dynamic bindings listing, and 1-turn pre-injected analytics.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using HUDnopy.Models;

namespace HUDnopy.Services.AiCopilot;

/// <summary>
/// Builds prefix-cache-friendly COVAS system prompts combining invariant rules/schemas,
/// compact filtered JSON telemetry, and zero-round-trip pre-injected local analytics.
/// </summary>
internal sealed class AiPromptBuilder
{
    private readonly BindingsService _bindingsService;
    private readonly GalnetService _galnetService;
    private readonly GalaxyStatusService _galaxyStatus;
    private readonly AiQueryExecutor _queryExecutor;
    private readonly AiConfigProposalManager _proposalManager;
    private readonly Func<CockpitRadioService?> _getCockpitRadio;
    private readonly Func<PowerplayTacticalService?>? _getPowerplayTactical;
    private readonly Func<StreamerPrivacyService?>? _getStreamerPrivacy;

    private static readonly JsonSerializerOptions CompactTelemetryJsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static readonly ConditionalWeakTable<IReadOnlyList<StoredShipItem>, List<NormalizedStoredShipEntry>> StoredShipsNormCache = new();
    private static readonly ConditionalWeakTable<IReadOnlyList<MaterialItem>, List<NormalizedNameEntry>> MaterialsNormCache = new();
    private static readonly ConditionalWeakTable<IReadOnlyList<BackpackItem>, List<NormalizedNameEntry>> BackpackNormCache = new();
    private static readonly ConditionalWeakTable<IReadOnlyList<MarketCommodityItem>, List<NormalizedNameEntry>> MarketNormCache = new();
    private static readonly ConditionalWeakTable<IReadOnlyList<SystemFactionItem>, List<(string RawName, string NormName)>> FactionsNormCache = new();
    private static readonly ConditionalWeakTable<IReadOnlyList<EngineerProgressItem>, List<(string NormFull, string[] NormTokens)>> EngineersNormCache = new();
    private static readonly ConditionalWeakTable<IReadOnlyList<PassengerItem>, List<(string NormType, string NormDest)>> PassengersNormCache = new();

    private sealed record NormalizedStoredShipEntry(
        string ShipType,
        string NormType,
        string[] NormTypeTokens,
        string ShipName,
        string NormName,
        string StarSystem,
        string NormSystem);

    private sealed record NormalizedNameEntry(
        string RawName,
        string DisplayName,
        string NormDisplay);

    private static readonly (string Alias, string Canonical)[] MarketCommoditySpanishAliases =
    {
        ("platino", "platinum"), ("platine", "platinum"), ("platin", "platinum"), ("платин", "platinum"),
        ("oro", "gold"), ("ouro", "gold"), ("золот", "gold"),
        ("plata", "silver"), ("argent", "silver"), ("silber", "silver"), ("prata", "silver"), ("серебр", "silver"),
        ("tritio", "tritium"), ("трити", "tritium"),
        ("acero", "steel"), ("acier", "steel"), ("stahl", "steel"), ("aco", "steel"), ("стал", "steel"),
        ("titanio", "titanium"), ("titane", "titanium"), ("titan", "titanium"), ("титан", "titanium"),
        ("aluminio", "aluminium"), ("алюмин", "aluminium"),
        ("cobre", "copper"), ("cuivre", "copper"), ("kupfer", "copper"), ("медь", "copper"), ("меди", "copper"),
        ("paladio", "palladium"), ("паллади", "palladium"),
        ("osmio", "osmium"), ("осми", "osmium"),
        ("diamante", "diamond"), ("diamant", "diamond"), ("алмаз", "diamond"),
        ("painita", "painite"), ("паинит", "painite"),
        ("monacita", "monazite"), ("монацит", "monazite"),
        ("musgravita", "musgravite"), ("benitoita", "benitoite"),
        ("alejandrita", "alexandrite"), ("opalo", "opal"), ("опал", "opal"), ("berilio", "beryllium")
    };

    private static readonly (string Alias, string Canonical)[] MaterialSpanishAliases =
    {
        ("selenio", "selenium"), ("hierro", "iron"), ("carbono", "carbon"), ("azufre", "sulphur"),
        ("fosforo", "phosphorus"), ("niquel", "nickel"), ("arsenico", "arsenic"), ("polonio", "polonium"),
        ("itrio", "yttrium"), ("tecnecio", "technetium"), ("rutenio", "ruthenium"), ("telurio", "tellurium"),
        ("antimonio", "antimony"), ("vanadio", "vanadium"), ("cromo", "chromium"), ("manganeso", "manganese"),
        ("germanio", "germanium"), ("tungsteno", "tungsten"), ("molibdeno", "molybdenum"), ("cadmio", "cadmium"),
        ("mercurio", "mercury"), ("niobio", "niobium"), ("estano", "tin"), ("zinc", "zinc"), ("circonio", "zirconium")
    };

    public AiPromptBuilder(
        BindingsService bindingsService,
        GalnetService galnetService,
        GalaxyStatusService galaxyStatus,
        AiQueryExecutor queryExecutor,
        AiConfigProposalManager proposalManager,
        Func<CockpitRadioService?> getCockpitRadio,
        Func<PowerplayTacticalService?>? getPowerplayTactical = null,
        Func<StreamerPrivacyService?>? getStreamerPrivacy = null)
    {
        _bindingsService = bindingsService;
        _galnetService = galnetService;
        _galaxyStatus = galaxyStatus;
        _queryExecutor = queryExecutor;
        _proposalManager = proposalManager;
        _getCockpitRadio = getCockpitRadio;
        _getPowerplayTactical = getPowerplayTactical;
        _getStreamerPrivacy = getStreamerPrivacy;
    }

    /// <summary>
    /// Builds a prefix-cache-friendly system prompt: static rules, query/action schemas, and memory go FIRST
    /// (enabling automatic Ollama KV cache and Gemini/OpenAI implicit prefix caching), followed by compact
    /// filtered JSON live telemetry and contextually relevant sections + 1-turn pre-injected analytics.
    /// </summary>
    public string BuildSystemPrompt(AppConfig cfg, ShipState s, string? userPrompt = null, bool allowActions = true, ResolvedCovasProfile? resolvedProfile = null)
    {
        var profile = resolvedProfile ?? ShipCovasProfileResolver.ResolveActiveProfile(cfg, s);
        string personality = profile.Personality switch
        {
            "tactical" => "Eres un oficial táctico militar conciso y directo a bordo de una nave de Elite Dangerous.",
            "scientist" => "Eres un oficial científico entusiasta especializado en astrofísica y exobiología en Elite Dangerous.",
            "sarcastic" => "Eres un copiloto veterano con humor seco y ligeramente sarcástico, pero siempre leal y útil.",
            "custom" when !string.IsNullOrWhiteSpace(profile.CustomPrompt) => profile.CustomPrompt.Trim(),
            _ => "Eres COVAS, el ordenador de a bordo profesional, claro y conciso de Elite Dangerous."
        };

        string verbosityRule = (profile.Verbosity ?? "normal").Trim().ToLowerInvariant() switch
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
            {
                string safeMem = AiTextUtilities.StripInternalTags(mem);
                if (!string.IsNullOrWhiteSpace(safeMem))
                    sb.AppendLine($"- {safeMem}");
            }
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
        sb.AppendLine("- Objetivo/Salud APIs/Radio/Marcadores: [[QUERY:TARGET|now]] | [[QUERY:SERVICES_HEALTH|now]] | [[QUERY:RADIO|status]] | [[QUERY:BOOKMARKS|now]]");
        sb.AppendLine("- Síntesis/Odyssey/Valor sin vender/Eventos recientes: [[QUERY:SYNTHESIS|now]] | [[QUERY:ODYSSEY_GEAR|now]] | [[QUERY:EXOBIO_VALUE|now]] | [[QUERY:RECENT_EVENTS|<filtro>]]");
        // Build optional external-integration query list once per stable AppConfig combination (preserves KV/prefix cache).
        if (cfg.EnableEdsmSync)
            sb.AppendLine("- Otro sistema EDSM: [[QUERY:SYSTEM|<NombreSistema>]] | Tráfico/Peligro EDSM: [[QUERY:EDSM_TRAFFIC|<NombreSistema>]] | Distancia 3D: [[QUERY:EDSM_DISTANCE|<Origen>|<Destino>]] | Descubrimiento EDSM: [[QUERY:EDSM_DISCOVERY|<NombreSistema>]] | Estaciones EDSM: [[QUERY:EDSM_STATIONS|<NombreSistema>]] | Sistemas cercanos EDSM: [[QUERY:EDSM_NEARBY|<Sistema>|<RadioAL>]]");
        if (cfg.EnableSpanshSystemData)
        {
            sb.AppendLine("- Dump Spansh actual: [[QUERY:SPANSH_SYSTEM|now]]");
            sb.AppendLine("- Spansh servicios/cuerpos/carriers/comercio/minería: [[QUERY:SPANSH|<material_trader|tech_broker|interstellar_factors|tritium>]] | [[QUERY:SPANSH_BODIES|<Material>]] | [[QUERY:SPANSH_CARRIERS|<Servicio>]] | [[QUERY:SPANSH_TRADE|now]] | [[QUERY:SPANSH_MINING|<Mineral>]]");
        }
        if (cfg.EnableSpanshFactionsDump)
            sb.AppendLine("- Índice offline de facciones Spansh: [[QUERY:FACTION|<NombreFacción>]]");
        if (cfg.EnableArdentMarketApi || cfg.EnableEdastroDssa || cfg.EnableEliteBgsWatchlist || cfg.EnableInaraSync)
        {
            var extParts = new List<string>(5);
            if (cfg.EnableArdentMarketApi)
            {
                extParts.Add("[[QUERY:ARDENT|<Mercancía>|<sell|buy>|<opcional:carriers>]]");
                extParts.Add("[[QUERY:CARGO_BEST_SELL|now]]");
            }
            if (cfg.EnableEdastroDssa) extParts.Add("[[QUERY:DSSA|nearest]]");
            if (cfg.EnableEliteBgsWatchlist) extParts.Add("[[QUERY:BGS|watchlist]]");
            if (cfg.EnableInaraSync) extParts.Add("[[QUERY:INARA|<CMDR|cgs>]]");
            sb.AppendLine($"- Integraciones comunidad: {string.Join(" | ", extParts)}");
        }
        if (cfg.EnableGalpedia)
            sb.AppendLine("- Historia estación Galpedia: [[QUERY:GALPEDIA|<Estación>]]");
        sb.AppendLine($"- Bitácora Journals: [[QUERY:LOGBOOK|<summary|system:Nombre>]]{(cfg.EnableFrontierCapi ? " | Diario oficial Frontier: [[QUERY:CAPI_JOURNAL|<today|YYYY-MM-DD>]]" : "")} | Estación local: [[QUERY:STATION|<shipyard|outfitting|market>|<filtro>]]");
        sb.AppendLine("- Seguridad/Emergencia/GCZ/Encuentros: [[QUERY:FLIGHT_SAFETY|now]] | [[QUERY:EMERGENCY|now]] | [[QUERY:GROUND_CZ|now]] | [[QUERY:TACTICAL_ENCOUNTERS|<recent|nombre>]] | [[QUERY:WING_SYNC|now]]");
        sb.AppendLine("- Nave/Construcción/Riesgo/Comercio: [[QUERY:BUILD_COMPARE|now]] | [[QUERY:AT_RISK|now]] | [[QUERY:JUMP_SANDBOX|<empty|toneladas>]] | [[QUERY:AUTONOMY|now]] | [[QUERY:PAD_GUARD|now]] | [[QUERY:BULK_TAX|now]] | [[QUERY:QUICK_FLIP|now]] | [[QUERY:STORED_MODULES|now]] | [[QUERY:UNLOCK_ROADMAP|now]] | [[QUERY:RARE_GOODS|now]]");
        sb.AppendLine("- Controles/Guías/Sistema/Colonización: [[QUERY:CONTROLS|<all|flight|combat|srv|onfoot|fss|camera|filtro>]] | [[QUERY:SURFACE_GUIDE|<especie|sitio>]] | [[QUERY:ASTROPHOTOGRAPHY|now]] | [[QUERY:RAVEN_COLONIAL|now]] | [[QUERY:SYSTEM_HEALTH|now]]");
        sb.AppendLine("- Operaciones/Mantenimiento/Combate/Lore: [[QUERY:FLIGHT_OPS|<all|checklist|glide|route|buckyball>]] | [[QUERY:SHIP_CARE|<all|integrity|carrier|asteroids|smuggling|notes>]] | [[QUERY:COMBAT_EXT|<all|ax|notoriety|slf|postmortem|afk|cqc|comms>]] | [[QUERY:LORE_CODEX|<all|codex|lore|cadet|profiles|vision>]]");

        if (allowActions && cfg.AiAllowActions)
        {
            sb.AppendLine();
            sb.AppendLine("=== ACCIONES (OPCIONAL, AL FINAL) ===");
            sb.AppendLine($"- Control/Macro: [[ACTION:BIND|<ActionId>]] → {BuildDynamicBindingsPromptList(s)}");
            sb.AppendLine($"- GalNet voz completa: [[ACTION:GALNET_READ|<1..N>]]{(cfg.EnableSpanshSystemData ? " | Spansh: [[ACTION:SPANSH|<material_trader|tech_broker|interstellar_factors|tritium>]]" : "")}");
            if (cfg.EnableSpanshSystemData)
            {
                sb.AppendLine("- Ruta Spansh: [[ACTION:SPANSH_ROUTE|<neutron|riches|exomastery|carrier|ammonia|tourist|galaxy>|<Destino>]] | Ítem: [[ACTION:SPANSH_ITEM|<Nombre>|<true|false LYR>]]");
                sb.AppendLine("- Comercio/Minería/Colonización: [[ACTION:SPANSH_TRADE|now]] | [[ACTION:SPANSH_MINING|<Mineral>]] | [[ACTION:COLONISATION_SUPPLIER|now]]");
            }
            var intActions = new List<string> { "[[ACTION:GALAXY_REFRESH|now]]", "[[ACTION:ALERTS_CLEAR|now]]", "[[ACTION:TOGGLE_INTEGRATION|<api>|<on|off>]]" };
            if (cfg.EnableFrontierCapi) { intActions.Add("[[ACTION:CAPI_SYNC|now]]"); intActions.Add("[[ACTION:CAPI_JOURNAL|today]]"); }
            if (cfg.EnableEliteBgsWatchlist)
            {
                intActions.Add("[[ACTION:BGS_REFRESH|now]]");
                intActions.Add("[[ACTION:BGS_WATCH_ADD|<Facción>]]");
                intActions.Add("[[ACTION:BGS_WATCH_REMOVE|<Facción>]]");
            }
            if (cfg.EnableInaraSync) intActions.Add("[[ACTION:INARA_OPEN|<system|station|commodity|commander>|<Objetivo>]]");
            if (cfg.EnableArdentMarketApi) intActions.Add("[[ACTION:ARDENT_SEARCH|<Mercancía>|<sell|buy>]]");
            if (cfg.EnableEdastroDssa) intActions.Add("[[ACTION:DSSA_FIND|now]]");
            sb.AppendLine($"- Integraciones y alertas: {string.Join(" | ", intActions)}");
            sb.AppendLine("- Radio de cabina: [[ACTION:RADIO|<play|stop|volume:0..100|autodj:on|off|dsp:hifi|cockpit|comms|NombreEmisora>]]");
            sb.AppendLine("- Wishlist: [[ACTION:WISHLIST_ADD|<fsd_range_g5|fsd_mass_manager|thrusters_dirty_g5|pp_armoured_g5|pp_overcharged_g5|pd_charge_g5|shield_thermal_g5|mc_overcharged_g5|hull_heavy_g5|odyssey_suit_g5|odyssey_weapon_g5>]] | [[ACTION:WISHLIST_CLEAR|now]]");
            sb.AppendLine("- Pips/Minería/Sesión/Superficie: [[ACTION:PIP_PRESET|<combat|tank|escape|explore|mining|balanced>]] | [[ACTION:MINING_FILTER|<minerales>|<porcentaje>]] | [[ACTION:RESET_SESSION|<combat|mining>]] | [[ACTION:SURFACE_TARGET|<lat>|<lon>]]");
            string discordActions = cfg.EnableDiscord
                ? " | [[ACTION:DISCORD|<Mensaje>]] | [[ACTION:DISCORD_SUMMARY|<session|ship>]] | [[ACTION:DISCORD_EXPEDITION|now]] | [[ACTION:DISCORD_SCREENSHOT|<Pie de foto>]] | [[ACTION:DISCORD_CARRIER|now]] | [[ACTION:DISCORD_BUILD|now]]"
                : "";
            sb.AppendLine($"- Memoria/Timer/Voz/Pausa: [[ACTION:REMEMBER|<dato>]] | [[ACTION:FORGET|<texto>]] | [[ACTION:TIMER|<min>|<motivo>]] | [[ACTION:TRITIUM_CALC|<AL>]] | [[ACTION:VOICE_RATE|<+1|-1|0>]]{discordActions} | [[ACTION:DELAY|<ms>]]");
            sb.AppendLine("- Utilidades/Ventana: [[ACTION:NOTE|<texto>]] | [[ACTION:COPY|<Sistema>]] | [[ACTION:BOOKMARK|<Etiqueta>]] | [[ACTION:NAV_BOOKMARK|<Etiqueta|EXO>]] | [[ACTION:EXPORT_SHIP|<edsy|coriolis>]] | [[ACTION:HUD_MODE|<overlay|fullscreen|normal>]] | [[ACTION:UI|<dashboard|flight|navigation|operations|inventory|activity|controls|overlay>]] | [[ACTION:LOGBOOK_GENERATE|<session|7d|30d|expedition>]] | [[ACTION:COMMS_REPLY|<presetId|canal|mensaje>]] | [[ACTION:DISCOVERY_CARD|now]] | [[ACTION:FLIGHT_RECORDER|<start|stop|status>]] | [[ACTION:MOBILE_PUSH|<mensaje>]]");
        }
        if (allowActions)
        {
            sb.AppendLine("CAMBIOS DE CONFIGURACIÓN (SIEMPRE CON CONFIRMACIÓN TÁCTIL): NUNCA digas que ya has aplicado un cambio de configuración por tu cuenta; di brevemente que lo propones y añade OBLIGATORIAMENTE al final de tu respuesta la etiqueta exacta [[PROPOSE_CONFIG|<Clave>|<Valor>|<Pregunta breve de confirmación>]] (HUDnopy mostrará botones ✓/✕ al comandante). IMPORTANTE: SOLO emite [[PROPOSE_CONFIG|...]] cuando conozcas el valor concreto en dígitos/booleano (p. ej. 50, true, false; NUNCA vacío ni en palabras). Si el comandante no ha especificado un valor concreto, pregúntale primero SIN emitir la etiqueta.");
            sb.AppendLine("Ejemplos: [[PROPOSE_CONFIG|RemoveBgsFaction|Jerome Archer|¿Quitar a Jerome Archer del seguimiento BGS?]] | [[PROPOSE_CONFIG|AudioVoiceVolumePercent|80|¿Poner el volumen de voz COVAS al 80%?]] | [[PROPOSE_CONFIG|FuelLowThresholdPercent|30|¿Cambiar aviso de combustible bajo al 30%?]]");
            sb.AppendLine("Claves permitidas: EnableEliteBgsWatchlist, AddBgsFaction, RemoveBgsFaction, EnableEdsmSync, EnableInaraSync, EnableEddnUpload, EnableFrontierCapi, EnableSpanshSystemData, EnableArdentMarketApi, EnableGalpedia, EnableEdastroDssa, EnableCanonnUpload, EnableDiscord, EnableRavenColonial, EnableMobilePush, EnableWingSync, EnableObsOverlay, EnableMcpServer, EnableHardwareApi, EnableHardwareActions, EnablePrometheusMetrics, RadioAutoContextEnabled, RadioDspMode (hifi|cockpit|comms), WhisperUseGpuVulkan, NightModeSetting (off|on|auto), AiRequireWakeWord, AiWakeWord, AiWakeWordFollowUpEnabled, AiWakeWordFollowUpSeconds, AiPttAutoStopOnSilence, AiAutoDisableWhenNoMic, AiSpeakReplies, WhisperModelId (tiny|base|small), AudioMasterVolumePercent (0..100), AudioMasterMuted, AudioVoiceVolumePercent (0..100), AudioVoiceMuted, AlertSoundVolumePercent (0..100), AudioAlertsMuted, RadioVolumePercent (0..100), AudioRadioMuted, SpeechRate (-5..5), AudioVoiceDspMode (natural|covas|eva), AudioRogerBeepEnabled, FuelLowThresholdPercent (10..60), FuelCriticalThresholdPercent (5..30, menor que FuelLowThresholdPercent), HullCriticalThresholdPercent (15..80), HighGravityThresholdG (0.5..5.0).");
        }

        string normalizedPrompt = AiTextUtilities.NormalizeVoiceMatchText(userPrompt ?? "", null);
        StreamerPrivacySettings? privacySnapshot = _getStreamerPrivacy?.Invoke()?.GetSettingsSnapshot();
        // =====================================================================
        // 2. COMPACT FILTERED JSON TELEMETRY (Dynamic suffix, pruned by intent)
        // =====================================================================
        sb.AppendLine();
        sb.AppendLine("=== TELEMETRÍA EN VIVO (JSON COMPACTO) ===");
        sb.AppendLine(BuildCompactTelemetryJson(cfg, s, normalizedPrompt, privacySnapshot));

        // =====================================================================
        // 3. PRE-INJECTED 1-TURN ANALYTICS (Eliminates 2nd LLM round-trip)
        // =====================================================================
        string preInjected = BuildPreInjectedAnalytics(cfg, s, userPrompt, normalizedPrompt, privacySnapshot);
        if (!string.IsNullOrWhiteSpace(preInjected))
        {
            sb.AppendLine();
            sb.AppendLine("=== DATOS ANALÍTICOS PRE-CARGADOS PARA ESTA CONSULTA ===");
            sb.AppendLine(preInjected);
        }

        string? extSummary = _queryExecutor.GetRecentExternalQuerySummary();
        if (!string.IsNullOrWhiteSpace(extSummary))
        {
            string cleanExtSummary = AiTextUtilities.StripInternalTags(extSummary);
            if (!string.IsNullOrWhiteSpace(cleanExtSummary))
            {
                sb.AppendLine();
                sb.AppendLine("=== ÚLTIMA CONSULTA EXTERNA (REFERENCIA PARA SEGUIMIENTO) ===");
                sb.AppendLine(cleanExtSummary);
            }
        }

        return sb.ToString();
    }

    /// <summary>
    /// Builds a compact list of keyboard-bound actions and macros relevant to the active vehicle mode
    /// (Main Ship, SRV, Fighter, or On-Foot) from the commander's live .binds profile.
    /// </summary>
    private string BuildDynamicBindingsPromptList(ShipState s)
    {
        var all = _bindingsService.Bindings;
        if (all is null || all.Count == 0)
            return "LandingGearToggle, ShipSpotLightToggle, ToggleCargoScoop, DeployHardpointToggle, NightVisionToggle";

        IEnumerable<GameBinding> filtered = all.Where(static b =>
            b.HasKeyboardBind || string.Equals(b.PrimaryDevice, "Macro", StringComparison.OrdinalIgnoreCase));

        if (s.OnFoot)
        {
            filtered = filtered.Where(static b =>
                b.Category.Contains("Pie", StringComparison.OrdinalIgnoreCase) ||
                b.Category.Contains("Macro", StringComparison.OrdinalIgnoreCase) ||
                b.ActionId.StartsWith("Humanoid", StringComparison.OrdinalIgnoreCase));
        }
        else if (s.InSRV)
        {
            filtered = filtered.Where(static b =>
                b.Category.Contains("SRV", StringComparison.OrdinalIgnoreCase) ||
                b.Category.Contains("Paneles", StringComparison.OrdinalIgnoreCase) ||
                b.Category.Contains("Macro", StringComparison.OrdinalIgnoreCase));
        }
        else if (s.InFighter)
        {
            filtered = filtered.Where(static b =>
                b.Category.Contains("Combate", StringComparison.OrdinalIgnoreCase) ||
                b.Category.Contains("Energía", StringComparison.OrdinalIgnoreCase) ||
                b.Category.Contains("Caza", StringComparison.OrdinalIgnoreCase) ||
                b.Category.Contains("Macro", StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            filtered = filtered.Where(static b =>
                !b.Category.Contains("Pie", StringComparison.OrdinalIgnoreCase) &&
                !b.Category.Contains("SRV", StringComparison.OrdinalIgnoreCase) &&
                !b.Category.Contains("Otros", StringComparison.OrdinalIgnoreCase));
        }

        var ids = filtered.Select(static b => b.ActionId).Distinct(StringComparer.OrdinalIgnoreCase).Take(45).ToList();
        return ids.Count > 0 ? string.Join(", ", ids) : "LandingGearToggle, ShipSpotLightToggle, ToggleCargoScoop";
    }

    /// <summary>
    /// Serializes only non-empty, contextually relevant ShipState fields into minified JSON
    /// to cut prompt token usage by 60-70% without losing precision.
    /// </summary>
    private string BuildCompactTelemetryJson(AppConfig cfg, ShipState s, string normalizedPrompt, StreamerPrivacySettings? preCapturedPrivacy = null)
    {
        string p = normalizedPrompt;
        StreamerPrivacySettings? privacySettings = preCapturedPrivacy ?? _getStreamerPrivacy?.Invoke()?.GetSettingsSnapshot();
        bool privacyDesktop = privacySettings is { } activePs &&
            StreamerPrivacyService.ShouldRedact(activePs, "desktop");
        bool hideLocation = privacyDesktop && privacySettings!.Value.HideLocation;
        bool hideCredits = privacyDesktop && privacySettings!.Value.HideCredits;
        // When userPrompt is null (direct multimodal voice audio), include all compact telemetry summaries
        // (~150 tokens) so Gemini can answer in 1 single turn instead of emitting [[QUERY:...]] for a 2nd turn.
        bool isDirectAudioTurn = string.IsNullOrWhiteSpace(p);
        bool general = isDirectAudioTurn ||
            AiTextUtilities.ContainsAny(p, "estado", "resumen", "status", "report", "informe", "chequeo", "pre-vuelo", "preflight", "sesion", "todo",
                "resume", "rapport", "bilan", "etat", "statut", "session", "tout",
                "bericht", "ubersicht", "sitzung", "alles",
                "сводк", "отчет", "статус", "состояни", "сесси", "все",
                "resumo", "relatorio", "sessao", "tudo");

        string normCarrier = string.IsNullOrWhiteSpace(s.Carrier?.Name)
            ? ""
            : AiTextUtilities.NormalizeVoiceMatchText(s.Carrier.Name, null);
        bool mentionsCarrierName = normCarrier.Length >= 3 &&
            p.Contains(normCarrier, StringComparison.OrdinalIgnoreCase);

        bool wantGalnet = AiTextUtilities.ContainsAny(p, "galnet", "notic", "news", "lore", "thargoid", "bolet", "actualidad", "artic",
            "actualit", "nouvell", "nachricht", "neuigkeit", "новост", "таргоид", "noticias", "novidad");
        bool wantCarrier = general || mentionsCarrierName || AiTextUtilities.ContainsAny(p, "carrier", "portanaves", "tritio", "tritium", "трити",
            "flota", "fleet", "flotte", "флот", "almacen", "stored", "stocke", "gelagert", "хранил", "armazen",
            "bartender", "barman", "бармен", "porte-vaisseau", "tragership", "flottentrager", "авианосец", "флотоносец", "porta-naves",
            "cg", "comunit", "community goal", "objectif communaut", "gemeinschaftsziel", "цель сообщества", "objetivo comunit");
        bool wantMarketCargo = general || AiTextUtilities.ContainsAny(p, "carga", "cargo", "cargaison", "fracht", "груз", "commodit", "tonelad", "tonn", "тонн",
            "a bordo", "bodega", "soute", "laderaum", "трюм", "porao",
            "vend", "compr", "buy", "sell", "achet", "kauf", "verkauf", "прод", "куп",
            "mercad", "market", "marche", "markt", "рынок", "рынк", "ofert",
            "astillero", "shipyard", "chantier", "werft", "верф", "estaleiro",
            "equipamiento", "outfitting", "equipement", "ausrustung", "снаряжен", "equipamento",
            "modulo", "module", "модул", "nave", "ship", "vaisseau", "schiff", "корабл",
            "demanda", "demand", "precio", "price", "prix", "preis", "цен", "preco", "pagan", "suelto");
        bool wantMissions = general || AiTextUtilities.ContainsAny(p, "misi", "mission", "auftrag", "auftrage", "мисси", "missao", "missoes",
            "masacre", "massacre", "massaker", "резн",
            "pasajer", "passenger", "passager", "passagier", "пассажир", "passageir", "vip",
            "recompensa", "reward", "recompense", "belohnung", "наград", "caduc", "expir", "ablauf", "истек",
            "combate", "combat", "kampf", "бой", "бою", "bajas", "kill",
            "miner", "minando", "mining", "minage", "bergbau", "добыч", "шахт", "minerac",
            "refinad", "refiner", "raffiner", "очист", "asteroide", "asteroid", "астероид", "prospect", "picando",
            "coloniz", "colonis", "kolonis", "колониз");
        bool wantExplore = general || AiTextUtilities.ContainsAny(p, "explor", "planeta", "planet", "планет", "cuerpo", "body", "corps", "korper", "тело", "тел", "corpo",
            "mapear", "scan", "скан", "bio", "exobio", "gravedad", "gravity", "gravite", "gravitation", "schwerkraft", "гравитац", "gravidade",
            "ruta", "route", "маршрут", "rota", "salto", "jump", "saut", "sprung", "прыж",
            "facci", "faction", "fraktion", "фракц", "facao", "bgs", "tick", "tic", "tik", "uttik", "тик",
            "servidor", "server", "serveur", "сервер", "powerplay", "merit", "mérit", "merito", "verdienst", "заслуг",
            "politic", "politique", "politik", "политик");
        bool wantEng = general || AiTextUtilities.ContainsAny(p, "ingenier", "engineer", "ingenieur", "инженер", "engenheir",
            "wishlist", "lista de deseos", "souhait", "wunschlist", "список желан", "lista de desejos",
            "material", "materiau", "материал", "modulo", "module", "модул", "fsd",
            "arma", "weapon", "arme", "waffe", "оруж", "escudo", "shield", "bouclier", "schild", "щит",
            "motor", "thruster", "propulseur", "triebwerk", "двигат", "propulsor",
            "dan", "damag", "endommage", "beschadigt", "поврежд", "danific",
            "planta", "central", "power plant", "generateur", "kraftwerk", "реактор",
            "distribuidor", "distributor", "repartiteur", "verteiler", "распределит",
            "modificaci", "blindad", "sobrecargad", "integridad", "integrity", "integrite", "integritat", "целостн", "100%");
        bool wantSession = general || AiTextUtilities.ContainsAny(p, "hoy", "today", "aujourd", "heute", "сегодня", "hoje",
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
            ["hull"] = double.IsFinite(s.HullHealth) ? Math.Round(s.HullHealth, 1) : 0.0,
            ["shld"] = s.ShieldsUp ? "ON" : "OFF",
            ["fuel"] = string.Format(
                CultureInfo.InvariantCulture,
                "{0:0.0}/{1:0.0}t",
                double.IsFinite(s.FuelMain) ? s.FuelMain : 0.0,
                double.IsFinite(s.FuelMax) ? s.FuelMax : 0.0),
            ["cargo"] = $"{s.CargoUsed}/{s.CargoCapacity}t",
            ["sys"] = s.CurrentSystem
        };

        string loc = string.IsNullOrWhiteSpace(s.StationName) ? s.BodyName : s.StationName;
        if (!string.IsNullOrWhiteSpace(loc)) root["loc"] = loc;
        if (s.LimpetCount > 0) root["limpets"] = s.LimpetCount;
        if (!string.IsNullOrWhiteSpace(s.SecurityLevel)) root["sec"] = s.SecurityLevel;
        if (!string.IsNullOrWhiteSpace(s.Economy)) root["eco"] = s.Economy;
        string cleanNote = string.IsNullOrWhiteSpace(s.CurrentSystemNote)
            ? ""
            : AiTextUtilities.StripInternalTags(s.CurrentSystemNote);
        if (!string.IsNullOrWhiteSpace(cleanNote)) root["note"] = cleanNote;

        if (s.NavRoute.Count > 0)
        {
            int curIdx = s.NavRoute.FindIndex(static w => w.IsCurrentSystem);
            int remJumps = Math.Max(0, s.NavRoute.Count - 1 - Math.Max(0, curIdx));
            root["route"] = $"{remJumps} jumps left ({s.NavRoute.Count} waypoints), nextFuel:{(s.RouteHasNoFuelStar ? "NONE" : (s.JumpsToNextFuelStar?.ToString() ?? "?"))}";
        }

        if (s.AssignedLandingPad is int padNum && padNum > 0)
            root["pad"] = LandingPadLocatorService.Resolve(padNum, s.AssignedLandingStationType).FormatGuidance(cfg.InterfaceLanguage);

        var damaged = s.ShipModules.Where(static m => double.IsFinite(m.HealthPercent) && m.HealthPercent is >= 0 and < 85).OrderBy(static m => m.HealthPercent).Take(4)
            .Select(static m => $"{m.DisplayName}:{m.HealthPercent:0}%").ToList();
        if (damaged.Count > 0) root["dmg"] = damaged;

        if (s.ExobiologyTracker is { } exo)
        {
            string exoBody = hideLocation ? StreamerPrivacyService.RedactedTag : exo.BodyName;
            double curDist = double.IsFinite(exo.CurrentDistanceMeters) ? exo.CurrentDistanceMeters : 0.0;
            double reqDist = double.IsFinite(exo.RequiredDistanceMeters) ? exo.RequiredDistanceMeters : 0.0;
            root["exo"] = $"{exo.Species}@{exoBody} ({exo.SamplesCollected}/3, {curDist:0}/{reqDist:0}m)";
        }

        if (s.CurrentTarget is { } t && (!string.IsNullOrWhiteSpace(t.Ship) || !string.IsNullOrWhiteSpace(t.PilotName)))
        {
            string shd = t.ShieldHealth.HasValue ? $"{t.ShieldHealth.Value.ToString("0", CultureInfo.InvariantCulture)}%" : "?";
            string hull = t.HullHealth.HasValue ? $"{t.HullHealth.Value.ToString("0", CultureInfo.InvariantCulture)}%" : "?";
            root["target"] = $"{(string.IsNullOrWhiteSpace(t.Ship) ? "?" : t.Ship)} ({(string.IsNullOrWhiteSpace(t.PilotName) ? "?" : t.PilotName)},{t.LegalStatus},{t.Bounty.ToString("N0", CultureInfo.InvariantCulture)}CR,S:{shd} H:{hull})";
        }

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
                root["combat"] = hideCredits
                    ? $"{s.CombatSession.TotalKills} kills"
                    : $"{s.CombatSession.TotalKills} kills, {s.CombatSession.PendingCredits:N0}CR";
            if (s.MiningSession.TotalRefinedTons > 0)
                root["mining"] = $"{s.MiningSession.TotalRefinedTons}t ({(double.IsFinite(s.MiningSession.TonsPerHour) ? s.MiningSession.TonsPerHour : 0.0):0.0}t/h)";
            if (s.Colonisation.Resources.Count > 0)
            {
                long rem = 0;
                foreach (var r in s.Colonisation.Resources)
                {
                    long req = Math.Max(0L, r.RequiredAmount);
                    long prov = Math.Max(0L, r.ProvidedAmount);
                    if (req > prov)
                        rem = JournalEventHelpers.SaturatingAdd(rem, req - prov, 0, 0);
                }
                root["colonisationRemTons"] = rem;
            }
        }

        if (wantExplore)
        {
            if (s.UnsoldCartographyCredits > 0 || s.UnsoldExobiologyCredits > 0)
                root["unsold"] = $"carto:{s.UnsoldCartographyCredits:N0}CR, exo:{s.UnsoldExobiologyCredits:N0}CR";
            var unmapped = s.ExplorationBodies
                .Where(static b => !b.HasCompletedMapping && b.WasMapped != true && ((b.EstimatedCredits ?? 0) >= 500_000 || b.IsVirginBioLandable))
                .OrderByDescending(static b => b.EstimatedCredits ?? 0)
                .Take(4)
                .Select(static b => $"{b.BodyName}({b.BodyType}{(b.BiologicalSignalCount > 0 ? $",{b.BiologicalSignalCount}bio" : "")})").ToList();
            if (unmapped.Count > 0) root["unmappedValuable"] = unmapped;
            if (s.SystemFactions.Count > 0)
                root["factions"] = s.SystemFactions.OrderByDescending(static f => f.InfluencePercent).Take(3)
                    .Select(static f => $"{f.Name}:{f.InfluenceDisplay}({f.FactionState})").ToList();
            if (cfg.EnableEdsmSync && s.EdsmDiscoveryIntel is { } edsmDisc && !string.IsNullOrWhiteSpace(edsmDisc.SystemName))
                root["edsmDiscovery"] = edsmDisc.DiscoveryBadge;
            if (cfg.EnableEliteBgsWatchlist && s.WatchedBgsFactions.Count > 0)
                root["bgsWatch"] = s.WatchedBgsFactions.Take(4)
                    .Select(static f => $"{f.FactionName}@{f.SystemName}:{f.InfluenceDisplay}({f.State})").ToList();
            var gSnap = _galaxyStatus.Current;
            if (!string.IsNullOrWhiteSpace(gSnap.ServerMessage) || gSnap.LastBgsTickUtc.HasValue)
                root["server"] = $"{gSnap.ServerMessage ?? "?"} | BGS:{(gSnap.LastBgsTickUtc.HasValue ? gSnap.LastBgsTickUtc.Value.ToString("yyyy-MM-dd HH:mm") + "Z" : "?")}";
            if (!string.IsNullOrWhiteSpace(s.PowerplaySummary))
                root["powerplay"] = s.PowerplaySummary;
            string? ppTacticalCtx = _getPowerplayTactical?.Invoke()?.BuildCopilotContextSummary();
            if (!string.IsNullOrWhiteSpace(ppTacticalCtx))
                root["powerplayTactical"] = ppTacticalCtx;
        }

        if (wantCarrier)
        {
            if (s.Carrier is { } fc)
            {
                var carrierDict = new Dictionary<string, object?>
                {
                    ["name"] = $"{fc.Name} [{fc.Callsign}]",
                    ["sys"] = fc.System,
                    ["fuel"] = fc.Fuel,
                    ["freeSpace"] = fc.FreeSpace,
                    ["balance"] = fc.Balance
                };
                if (!string.IsNullOrWhiteSpace(fc.Destination))
                    carrierDict["dest"] = fc.Destination;
                root["carrier"] = carrierDict;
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
            if (cfg.EnableInaraSync && s.InaraProfile is { } ip && !string.IsNullOrWhiteSpace(ip.CommanderName))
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
                    string excerpt = AiTextUtilities.Truncate(a.Body, 240);
                    articles.Add($"[#{i + 1}{(i == 0 ? " LATEST" : "")}] ({a.DateDisplay}) {a.Title}: {excerpt}");
                }
                root["galnet"] = articles;
            }
        }

        if (wantSession)
        {
            double totalDistLy = double.IsFinite(s.SessionStats.TotalDistanceLy) ? s.SessionStats.TotalDistanceLy : 0.0;
            root["session"] = $"net:{s.SessionStats.NetCredits.ToString("+#,0;-#,0;0", CultureInfo.InvariantCulture)}CR, sys:{s.SessionStats.SystemsVisited}({totalDistLy.ToString("0.0", CultureInfo.InvariantCulture)}LY), scans:{s.SessionStats.BodiesScanned}, exo:{s.SessionStats.OrganicsAnalysed}";
        }

        return JsonSerializer.Serialize(root, CompactTelemetryJsonOptions);
    }

    /// <summary>
    /// Detects common analytical intents before Turn 1 and pre-injects the exact local report
    /// so COVAS answers in 1 single LLM round-trip instead of 2.
    /// </summary>
    internal string BuildPreInjectedAnalytics(ShipState s, string? userPrompt) =>
        BuildPreInjectedAnalytics(null, s, userPrompt, null);

    internal string BuildPreInjectedAnalytics(AppConfig? cfg, ShipState s, string? userPrompt, string? normalizedPromptOverride = null, StreamerPrivacySettings? preCapturedPrivacy = null)
    {
        if (string.IsNullOrWhiteSpace(userPrompt))
            return "";

        bool privacyDesktop = false;
        StreamerPrivacySettings privacy = default;
        if ((preCapturedPrivacy ?? _getStreamerPrivacy?.Invoke()?.GetSettingsSnapshot()) is { } ps &&
            StreamerPrivacyService.ShouldRedact(ps, "desktop"))
        {
            privacyDesktop = true;
            privacy = ps;
        }
        bool hideAnySensitive = privacyDesktop &&
            (privacy.HideLocation || privacy.HideCarrier || privacy.HideTargetsAndCmdr || privacy.HideCredits);

        string p = normalizedPromptOverride ?? AiTextUtilities.NormalizeVoiceMatchText(userPrompt, null);
        var chunks = new List<string>();

        // 1. Materials ranking / scarcity / fullness / specific grade (G1-G5) / specific material name
        string matFilter = AiTextUtilities.ContainsAny(p, "g5", "grado 5", "grado cinco", "grade 5", "grade five", "niveau 5", "stufe 5", "grad 5", "grau 5", "уровень 5", "5 класс") ? ":g5"
            : AiTextUtilities.ContainsAny(p, "g4", "grado 4", "grado cuatro", "grade 4", "grade four", "niveau 4", "stufe 4", "grad 4", "grau 4", "уровень 4", "4 класс") ? ":g4"
            : AiTextUtilities.ContainsAny(p, "g3", "grado 3", "grado tres", "grade 3", "grade three", "niveau 3", "stufe 3", "grad 3", "grau 3", "уровень 3", "3 класс") ? ":g3"
            : AiTextUtilities.ContainsAny(p, "g2", "grado 2", "grado dos", "grade 2", "grade two", "niveau 2", "stufe 2", "grad 2", "grau 2", "уровень 2", "2 класс") ? ":g2"
            : AiTextUtilities.ContainsAny(p, "g1", "grado 1", "grado uno", "grade 1", "grade one", "niveau 1", "stufe 1", "grad 1", "grau 1", "уровень 1", "1 класс") ? ":g1"
            : AiTextUtilities.ContainsAny(p, "bruto", "raw", "brut", "roh", "сырь", "элемент") ? ":raw"
            : AiTextUtilities.ContainsAny(p, "manufactur", "fabriq", "gefertigt", "промышлен", "manufatur") ? ":manufactured"
            : AiTextUtilities.ContainsAny(p, "codific", "encoded", "encode", "verschlusselt", "данны", "codif") ? ":encoded"
            : AiTextUtilities.ContainsAny(p, "odyssey", "taquilla", "locker", "casier", "spind", "шкаф", "armario") ? ":odyssey"
            : "";

        bool wantsMaterialSection = !string.IsNullOrEmpty(matFilter) || AiTextUtilities.ContainsAny(p, "material", "materiau", "материал", "taquilla", "locker", "casier", "spind", "odyssey", "mochila", "backpack", "sac a dos", "rucksack", "рюкзак");
        if (wantsMaterialSection)
        {
            if (AiTextUtilities.ContainsAny(p, "menos", "escas", "faltan", "bajo", "minimo", "poco", "lowest", "least", "low", "moins", "manque", "wenig", "niedrig", "мало", "не хват", "pouco", "falta"))
                chunks.Add(_queryExecutor.QueryMaterialInventory("lowest" + matFilter, s));
            else if (AiTextUtilities.ContainsAny(p, "lleno", "100", "completo", "tope", "mas tengo", "maximo", "sobra", "trader", "full", "highest", "most", "plein", "voll", "полн", "cheio", "max"))
                chunks.Add(_queryExecutor.QueryMaterialInventory("full" + matFilter, s));
            else if (!string.IsNullOrEmpty(matFilter))
                chunks.Add(_queryExecutor.QueryMaterialInventory(matFilter.TrimStart(':'), s));
            else if (AiTextUtilities.ContainsAny(p, "resumen", "cuantos", "inventario", "summary", "como ando", "como voy", "resume", "inventaire", "ubersicht", "inventar", "инвентар", "сводк", "resumo"))
                chunks.Add(_queryExecutor.QueryMaterialInventory("summary", s));
        }

        // Direct lookup when the user names a specific material (ES/EN aliases or exact inventory name)
        string? directMaterialQuery = FindMentionedMaterialName(s, p);
        if (!string.IsNullOrEmpty(directMaterialQuery))
            chunks.Add(_queryExecutor.QueryMaterialInventory(directMaterialQuery, s));

        if (chunks.Count >= 5) return string.Join("\n", chunks.Take(5));

        // 2. Missions urgency / rewards / massacre / cargo
        if (AiTextUtilities.ContainsAny(p, "mision", "mission", "auftrag", "auftrage", "мисси", "missao", "missoes", "masacre", "massacre", "massaker", "резн", "caduc", "vence", "expir", "ablauf", "истек"))
        {
            if (AiTextUtilities.ContainsAny(p, "caduc", "vence", "urgente", "antes", "expir", "urgent", "ablauf", "dringend", "истек", "срочн"))
                chunks.Add(_queryExecutor.QueryMissionsReport("urgent", s));
            else if (AiTextUtilities.ContainsAny(p, "masacre", "massacre", "massaker", "резн", "bajas", "kill"))
                chunks.Add(_queryExecutor.QueryMissionsReport("massacre", s));
            else if (AiTextUtilities.ContainsAny(p, "recompensa", "dinero", "pagan", "creditos", "reward", "recompense", "belohnung", "наград", "credit"))
                chunks.Add(_queryExecutor.QueryMissionsReport("rewards", s));
            else if (AiTextUtilities.ContainsAny(p, "carga", "bodega", "falta", "cargo", "cargaison", "fracht", "груз"))
                chunks.Add(_queryExecutor.QueryMissionsReport("cargo", s));
            else
                chunks.Add(_queryExecutor.QueryMissionsReport("summary", s));
        }

        if (chunks.Count >= 5) return string.Join("\n", chunks.Take(5));

        // 3. Colonisation trips & progress
        if (s.Colonisation.Resources.Count > 0 &&
            (AiTextUtilities.ContainsAny(p, "coloniz", "colonis", "kolonis", "колониз", "obra", "construccion", "construction", "bau", "строительств", "construcao", "acarrear", "estacion nueva") ||
             (AiTextUtilities.ContainsAny(p, "acero", "aluminio", "titanio", "steel", "aluminium", "titanium", "acier", "titane", "stahl", "titan", "aco", "сталь", "алюмин", "титан") && AiTextUtilities.ContainsAny(p, "falta", "entreg", "pendient", "estacion", "need", "deliver", "reste", "livrer", "fehlen", "liefern", "нужн", "достав", "entregar"))))
            chunks.Add(_queryExecutor.QueryOperationalReport("colonisation", s));

        if (chunks.Count >= 5) return string.Join("\n", chunks.Take(5));

        // 4. Exploration gravity / bio / route / factions
        if (AiTextUtilities.ContainsAny(p, "gravedad", "gravity", "gravite", "schwerkraft", "gravitation", "гравитац", "gravidade", "2g", "alta gravedad"))
            chunks.Add(_queryExecutor.QueryExplorationReport("gravity", s));
        if (AiTextUtilities.ContainsAny(p, "exobio", "biolog", "plantas", "especies", "plants", "species", "plantes", "especes", "pflanzen", "arten", "биолог", "растен", "виды"))
            chunks.Add(_queryExecutor.QueryExplorationReport("bio", s));
        if (AiTextUtilities.ContainsAny(p, "ruta", "route", "маршрут", "rota") && AiTextUtilities.ContainsAny(p, "salto", "jump", "saut", "sprung", "прыж", "repost", "fuel", "estrella", "star", "etoile", "stern", "звезд", "informe", "como", "parada", "destino", "final", "trazada", "how", "next", "prochain", "nachst", "следующ"))
            chunks.Add(_queryExecutor.QueryExplorationReport("route", s));
        var normFactions = GetNormalizedFactions(s.SystemFactions);
        string? matchedSystemFactionName = null;
        foreach (var nf in normFactions)
        {
            if (nf.NormName.Length >= 5 && p.Contains(nf.NormName, StringComparison.OrdinalIgnoreCase))
            {
                matchedSystemFactionName = nf.RawName;
                break;
            }
        }
        if (matchedSystemFactionName is not null || AiTextUtilities.ContainsAny(p, "faccion", "faction", "fraktion", "facao", "фракц", "bgs", "influencia", "influence", "einfluss", "влиян", "politico", "politic", "politique", "politik", "политик", "controla", "control"))
        {
            chunks.Add(_queryExecutor.QueryExplorationReport("factions", s));
            if (cfg?.EnableSpanshFactionsDump == true)
            {
                string? mentionedFaction = matchedSystemFactionName;
                if (mentionedFaction is null)
                {
                    foreach (var nf in normFactions)
                    {
                        if (nf.NormName.Length >= 3 && p.Contains(nf.NormName, StringComparison.OrdinalIgnoreCase))
                        {
                            mentionedFaction = nf.RawName;
                            break;
                        }
                    }
                }
                if (mentionedFaction is null)
                {
                    foreach (var bf in s.WatchedBgsFactions)
                    {
                        if (string.IsNullOrWhiteSpace(bf.FactionName))
                            continue;
                        string norm = AiTextUtilities.NormalizeVoiceMatchText(bf.FactionName, null);
                        if (norm.Length >= 3 && p.Contains(norm, StringComparison.OrdinalIgnoreCase))
                        {
                            mentionedFaction = bf.FactionName;
                            break;
                        }
                    }
                }
                if (!string.IsNullOrWhiteSpace(mentionedFaction))
                    chunks.Add(_queryExecutor.QuerySpanshFactionReport(mentionedFaction));
            }
        }
        if (cfg?.EnableSpanshSystemData == true &&
            AiTextUtilities.ContainsAny(p, "estacion", "estaciones", "station", "stations", "bahnhof", "станц", "spansh", "cuerpo", "cuerpos", "body", "bodies", "aterrizable", "landable") &&
            _queryExecutor.TryGetReadySpanshSystemSummary() is { } readySpansh)
        {
            chunks.Add(readySpansh);
        }

        if (chunks.Count >= 5) return string.Join("\n", chunks.Take(5));

        // 5. Profile ranks & engineers (also match direct engineer names)
        if (AiTextUtilities.ContainsAny(p, "rango", "rank", "rang", "ранг", "perfil", "profile", "profil", "профил", "elite", "rear admiral", "duke", "federacion", "imperio", "federation", "empire", "foderation", "imperium", "федерац", "импери", "hoja de servicio", "galones", "armada", "mercenario"))
            chunks.Add(_queryExecutor.QueryProfileReport("ranks", s));
        if (cfg?.EnableInaraSync != false &&
            AiTextUtilities.ContainsAny(p, "escuadron", "squadron", "escadron", "geschwader", "эскадриль", "esquadrao", "inara") &&
            s.InaraProfile is { } ip && !string.IsNullOrWhiteSpace(ip.CommanderName))
            chunks.Add($"Inara: {ip.CommanderName} | Escuadrón: {(string.IsNullOrWhiteSpace(ip.SquadronName) ? "ninguno" : $"{ip.SquadronName} ({ip.SquadronRank})")} | Lealtad: {ip.PreferredAllegiance}");
        var normEngineers = GetNormalizedEngineers(s.Engineers);
        bool mentionsEngineerName = normEngineers.Any(e =>
            (!string.IsNullOrEmpty(e.NormFull) && p.Contains(e.NormFull, StringComparison.OrdinalIgnoreCase)) ||
            e.NormTokens.Any(tok => p.Contains(tok, StringComparison.OrdinalIgnoreCase)));
        if (mentionsEngineerName || (AiTextUtilities.ContainsAny(p, "ingeniero", "engineer", "ingenieur", "инженер", "engenheir") && AiTextUtilities.ContainsAny(p, "grado", "grade", "niveau", "stufe", "grau", "уров", "desbloque", "unlock", "deblo", "freischalt", "открыт", "falta", "subir", "pendiente", "tengo", "progreso", "progress", "lista", "list", "liste", "список", "estado", "status", "resumen", "cuales", "todos", "all", "tous", "alle", "все")))
            chunks.Add(_queryExecutor.QueryProfileReport("engineers", s));

        if (chunks.Count >= 5) return string.Join("\n", chunks.Take(5));

        // 6. Fleet & Carrier reports (prioritize exact ship name, ship type, or stored system before generic fleet dump)
        var normShips = GetNormalizedStoredShips(s.StoredShips);
        var matchedStoredShip = normShips.FirstOrDefault(sh =>
            sh.NormName.Length >= 3 && p.Contains(sh.NormName, StringComparison.OrdinalIgnoreCase));
        if (matchedStoredShip is not null)
        {
            chunks.Add(_queryExecutor.QueryFleetReport($"ships:{matchedStoredShip.ShipName}", s));
        }
        else
        {
            string normActiveShip = string.IsNullOrWhiteSpace(s.ShipName)
                ? ""
                : AiTextUtilities.NormalizeVoiceMatchText(s.ShipName, null);
            if (normActiveShip.Length >= 3 && p.Contains(normActiveShip, StringComparison.OrdinalIgnoreCase))
                chunks.Add(_queryExecutor.QueryFleetReport($"ships:{s.ShipName}", s));
            else if (FindMentionedStoredShipFilter(s, p) is { } shipFilter)
                chunks.Add(_queryExecutor.QueryFleetReport($"ships:{shipFilter}", s));
            else if (AiTextUtilities.ContainsAny(p, "flota", "fleet", "flotte", "флот", "almacenad", "aparcad", "donde tengo", "cuantas naves", "stored", "stocke", "gelagert", "хранил", "armazen", "garaje", "hangar"))
                chunks.Add(_queryExecutor.QueryFleetReport("ships", s));
        }
        string normCarrierName = string.IsNullOrWhiteSpace(s.Carrier?.Name) ? "" : AiTextUtilities.NormalizeVoiceMatchText(s.Carrier.Name, null);
        bool mentionsCarrier = AiTextUtilities.ContainsAny(p, "portanaves", "carrier", "porte-vaisseau", "flottentrager", "авианосец", "флотоносец", "porta-naves") ||
            (normCarrierName.Length >= 3 && p.Contains(normCarrierName, StringComparison.OrdinalIgnoreCase));
        if (AiTextUtilities.ContainsAny(p, "modulos almacenados", "modulo guardado", "donde guarde", "stored modules", "modules stockes", "gelagerte module", "сохраненные модули", "modulos armazenados"))
            chunks.Add(_queryExecutor.QueryFleetReport("modules", s));
        if (AiTextUtilities.ContainsAny(p, "ordenes de mercado", "ordenes del portanaves", "carrier orders", "ordres du marche", "marktorders", "рыночные ордера", "ordens de mercado") ||
            (mentionsCarrier && AiTextUtilities.ContainsAny(p, "orden", "order", "ordre", "ордер", "ordem", "compra", "venta", "mercad", "market", "marche", "markt", "рынок")))
            chunks.Add(_queryExecutor.QueryFleetReport("orders", s));
        if (AiTextUtilities.ContainsAny(p, "servicios del portanaves", "servicios activos", "carrier services", "services du porte", "tragerdienste", "службы флотоносца", "servicos do porta"))
            chunks.Add(_queryExecutor.QueryFleetReport("services", s));
        if (AiTextUtilities.ContainsAny(p, "bartender", "barman", "бармен"))
            chunks.Add(_queryExecutor.QueryFleetReport("bartender", s));
        if (mentionsCarrier && AiTextUtilities.ContainsAny(p, "bodega", "carga", "mercancia", "cargo", "cargaison", "soute", "fracht", "laderaum", "груз", "трюм", "almacen", "porao"))
            chunks.Add(_queryExecutor.QueryFleetReport("cargo", s));
        if (mentionsCarrier && AiTextUtilities.ContainsAny(p, "mantenimiento", "upkeep", "entretien", "unterhalt", "содержан", "manutencao", "semanas", "weeks", "semaines", "wochen", "недел", "autonomia", "saldo", "balance", "finanz", "informe", "status", "espacio", "libre", "salto", "jump", "destino"))
            chunks.Add(_queryExecutor.QueryFleetReport("carrier", s));

        if (chunks.Count >= 5) return string.Join("\n", chunks.Take(5));

        // 7. Local Station Shipyard / Outfitting / Market / Cargo Profit
        if (AiTextUtilities.ContainsAny(p, "astillero", "shipyard", "chantier", "werft", "верф", "estaleiro", "naves disponibles", "que naves", "comprar nave", "venden naves"))
            chunks.Add(_queryExecutor.QueryStationSnapshot("shipyard", s));
        if (AiTextUtilities.ContainsAny(p, "equipamiento", "outfitting", "equipement", "ausrustung", "снаряжен", "equipamento"))
            chunks.Add(_queryExecutor.QueryStationSnapshot("outfitting", s));
        if (s.Market?.Available == true && s.Market.Items.Count > 0 &&
            AiTextUtilities.ContainsAny(p, "mercado", "market", "marche", "markt", "рынок", "рынк", "demanda", "demand", "precio", "price", "prix", "preis", "цен", "preco", "stock", "estacion", "station", "станц", "pagan", "suelto", "vender", "sell", "vendre", "verkauf", "прод"))
        {
            string? marketItem = FindMentionedMarketCommodity(s, p);
            if (!string.IsNullOrEmpty(marketItem))
                chunks.Add(_queryExecutor.QueryStationSnapshot($"market|{marketItem}", s));
        }
        if (AiTextUtilities.ContainsAny(p, "vale mi carga", "vender mi carga", "beneficio de la carga", "cargo profit", "valor de la bodega", "valeur de la cargaison", "frachtwert", "прибыль груза", "lucro da carga"))
            chunks.Add(_queryExecutor.QueryCargoProfitReport(s));

        if (chunks.Count >= 5) return string.Join("\n", chunks.Take(5));

        // 7b. Session, Mining, Combat & Community Goals
        if (AiTextUtilities.ContainsAny(p, "balance neto", "sistemas he visitado", "cuantos sistemas", "resumen de sesion", "session summary", "ganado hoy", "llevo hoy", "bilan de session", "sitzungsbericht", "итоги сессии", "resumo da sessao"))
            chunks.Add(_queryExecutor.QueryOperationalReport("session", s));
        if ((s.MiningSession.TotalRefinedTons > 0 || s.MiningSession.AsteroidsProspected > 0 || s.LastProspectedAsteroid is not null) &&
            AiTextUtilities.ContainsAny(p, "refinad", "refineria", "raffiner", "очист", "minando", "mineria", "mining", "minage", "bergbau", "добыч", "шахт", "minerac", "asteroide", "asteroid", "астероид", "prospect", "motherlode", "nucleo", "core", "picando", "piedra", "roca"))
            chunks.Add(_queryExecutor.QueryOperationalReport("mining", s));
        if (s.CombatSession.TotalKills > 0 &&
            AiTextUtilities.ContainsAny(p, "combate", "combat", "kampf", "бой", "бою", "caza de recompensas", "bonos", "bounty", "prime", "kopfgeld", "наград", "recompensas", "bajas", "kills", "credito por hora", "creditos por hora"))
            chunks.Add(_queryExecutor.QueryOperationalReport("combat", s));
        if (AiTextUtilities.ContainsAny(p, "community goal", "objetivo comunit", "objectif communaut", "gemeinschaftsziel", "цель сообщества", " cg") && s.CommunityGoals.Count > 0)
            chunks.Add($"Community Goals ({s.CommunityGoals.Count}): {string.Join(" | ", s.CommunityGoals.Take(5).Select(static g => $"{g.Title} en {g.StarSystem} ({g.StationName}) — {g.ProgressDisplay}, caduca {g.ExpiryDisplay}"))}");

        if (chunks.Count >= 5) return string.Join("\n", chunks.Take(5));

        // 8. Wishlist, Surface, Passengers, Server & Integrations status
        if (AiTextUtilities.ContainsAny(p, "wishlist", "lista de deseos", "liste de souhaits", "wunschliste", "список желаний", "lista de desejos", "que me falta para ingenier"))
            chunks.Add(_queryExecutor.QueryWishlistReport(s));
        if (AiTextUtilities.ContainsAny(p, "coordenada", "coordinate", "coordonnee", "koordinate", "координат", "latitud", "latitude", "breite", "широт", "longitud", "longitude", "lange", "долгот", "marcador", "superficie", "surface", "oberflache", "поверхност", "bookmark", "temperatura", "temperature", "температур", "kelvin", "rumbo", "heading", "cap ", "kurs", "курс", "brujula", "altitud", "altitude", "hohe", "высот"))
            chunks.Add(_queryExecutor.QuerySurfaceReport(s));
        var normPassengers = GetNormalizedPassengers(s.PassengerManifest);
        if (AiTextUtilities.ContainsAny(p, "pasajero", "cabina", "passenger", "passager", "passagier", "пассажир", "passageir", "turista", "tourist", "turismo", "турист", "vip") ||
            normPassengers.Any(pm =>
                (pm.NormType.Length >= 4 && p.Contains(pm.NormType, StringComparison.OrdinalIgnoreCase)) ||
                (pm.NormDest.Length >= 4 && p.Contains(pm.NormDest, StringComparison.OrdinalIgnoreCase))))
            chunks.Add(_queryExecutor.QueryPassengersReport(s));
        if (AiTextUtilities.ContainsAny(p, "servidor", "server", "serveur", "сервер", "tick", "tic", "tik", "uttik", "тик", "bgs", "integracion", "integration", "integracao", "интеграц", "apis", "api externa", "server status"))
            chunks.Add(_queryExecutor.QueryServerAndIntegrationsStatus(s));
        if (cfg?.EnableEdsmSync != false && AiTextUtilities.ContainsAny(p, "virgen", "descubierto", "first discovery", "premiere decouverte", "erstentdeckung", "первооткрыт", "primeira descoberta", "conocido en edsm") && s.EdsmDiscoveryIntel is { } edsmD)
            chunks.Add($"{edsmD.SystemName}: {edsmD.DiscoveryBadge}");
        if (cfg?.EnableEliteBgsWatchlist != false && AiTextUtilities.ContainsAny(p, "watchlist", "facciones seguidas", "conflicto", "conflict", "conflit", "konflikt", "конфликт", "guerra", "war", "guerre", "krieg", "войн", "eleccion", "election", "wahl", "выбор", "eleicao") && s.WatchedBgsFactions.Count > 0)
            chunks.Add($"EliteBGS Watchlist: {string.Join(" | ", s.WatchedBgsFactions.Take(6).Select(static f => $"{f.FactionName}@{f.SystemName}: {f.InfluenceDisplay} ({f.State})"))}");
        if (cfg?.EnableEdastroDssa != false && AiTextUtilities.ContainsAny(p, "dssa") && s.NearestDssaCarriers.Count > 0)
            chunks.Add($"DSSA cercanos en caché: {string.Join(" | ", s.NearestDssaCarriers.Take(4).Select(static c => $"{c.Callsign} {c.Name} en {c.SystemName} ({c.DistanceDisplay})"))}");
        if (AiTextUtilities.ContainsAny(p, "plataforma", "landing pad", "donde aterrizo", "bahia", "aire d atterrissage", "landeplatz", "посадочн", "pista"))
            chunks.Add(_queryExecutor.QueryLandingPadReport(s));
        if (!hideAnySensitive && AiTextUtilities.ContainsAny(p, "alerta", "alerte", "warnung", "оповещ", "тревог", "aviso", "peligro activo", "active alerts"))
            chunks.Add(_queryExecutor.QueryActiveAlertsReport());
        if (!privacyDesktop && AiTextUtilities.ContainsAny(p, "web hud", "web mfd", "codigo de sesion", "url del servidor", "session code", "code de session", "sitzungscode", "код сессии"))
            chunks.Add(_queryExecutor.QueryWebHudStatus());
        if (AiTextUtilities.ContainsAny(p, "sintesis", "sintetizar", "synthesi", "synthese", "синтез", "sintese", "inyeccion fsd", "inyeccion de fsd", "fsd injection", "fsd boost", "oxigeno", "oxygen", "oxygene", "sauerstoff", "кислород", "oxigenio", "aire", "soporte vital", "life support", "afmu"))
            chunks.Add(AiQueryExecutor.BuildSynthesisReadinessReport(s.MaterialsInventory));
        if (AiTextUtilities.ContainsAny(p, "a pie", "traje", "on foot", "suit", "combinaison", "anzug", "костюм", "пешком", "mochila", "backpack", "sac a dos", "rucksack", "рюкзак"))
            chunks.Add(_queryExecutor.QueryOdysseyGearReport(s));
        if (AiTextUtilities.ContainsAny(p, "sin vender", "en riesgo", "unsold", "non vendu", "unverkauft", "непродан", "nao vendido", "valor exobio", "cartografia acumulada"))
            chunks.Add(_queryExecutor.QueryExobioAndCartoValueReport(s));
        if (AiTextUtilities.ContainsAny(p, "acaba de pasar", "ultimo evento", "ultimos eventos", "recent events", "what happened", "derniers evenements", "letzte ereignisse", "последние события"))
            chunks.Add(_queryExecutor.QueryRecentEventsReport("", s));
        if (AiTextUtilities.ContainsAny(p, "modulo", "modulos", "module", "модул", "equipado", "equipados", "armamento", "loadout", "danado", "damaged", "endommage", "beschadigt", "поврежд", "danific", "hardpoints", "fsd") && s.ShipModules.Count > 0)
            chunks.Add(_queryExecutor.QueryShipLoadoutModules(AiTextUtilities.ContainsAny(p, "danado", "damaged", "endommage", "beschadigt", "поврежд", "danific") ? "damaged" : "all", s));
        if (AiTextUtilities.ContainsAny(p, "objetivo", "apunto", "target", "cible", "ziel", "цель", "alvo", "enemigo", "enemy", "ennemi", "feind", "враг", "inimigo", "subsistema", "subsystem") && s.CurrentTarget is not null)
            chunks.Add(_queryExecutor.QueryCurrentTargetReport(s));

        if (chunks.Count >= 5) return string.Join("\n", chunks.Take(5));

        bool hasConfigIntent = AiTextUtilities.ContainsAny(p,
            "ajust", "config", "configur", "setting", "param", "reglag", "einstell", "настрой", "параметр",
            "umbral", "threshold", "seuil", "schwellenwert", "порог",
            "whisper", "micro", "volumen", "volume", "lautst", "громк",
            "silenci", "mute", "muet", "stumm", "mudo", "тиш",
            "dsp", "roger", "pitido", "escala", "echelle", "skalier", "масштаб",
            "palabra clave", "wake word", "mot cle", "aktivierungswort", "ключев", "palavra chave",
            "push to talk", "ptt", "manos libres", "hands free", "mains libres", "freisprech", "свободные руки", "maos livres");
        bool hasChangeVerbWithDomain = AiTextUtilities.ContainsAny(p,
            "cambi", "change", "set ", "activar", "activ", "desactiv", "enable", "disable", "toggle",
            "subir", "bajar", "propon", "auditar", "audit", "habilit", "deshabilit", "выключ", "включ") &&
            AiTextUtilities.ContainsAny(p,
                "alerta", "alerte", "warnung", "оповещ", "тревог",
                "combustible", "fuel", "carburant", "treibstoff", "топлив", "combustivel",
                "casco", "hull", "gravedad", "gravity", "radio", "радио", "voz", "voice", "velocidad", "rate",
                "hablar", "speak", "fuente", "font", "idioma", "language",
                "integrac", "edsm", "spansh", "ardent", "galpedia", "dssa", "canonn", "discord", "bgs", "eddn", "inara", "capi");
        if (hasConfigIntent || hasChangeVerbWithDomain)
            chunks.Insert(0, _proposalManager.QueryAppConfigAudit(hideLocation: privacyDesktop && privacy.HideLocation));

        if (chunks.Count >= 5) return string.Join("\n", chunks.Take(5));

        if (AiTextUtilities.ContainsAny(p, "salud", "sante", "gesundheit", "здоров", "saude", "servicios externos", "integracion", "integration", "integracao", "интеграц", "eddn", "edsm", "inara", "capi", "services health", "falla", "fallan", "offline"))
            chunks.Add(_queryExecutor.QueryServicesHealthReport(s));
        if (AiTextUtilities.ContainsAny(p, "radio", "радио", "emisora", "station radio", "sender", "musica", "music", "musique", "musik", "музык", "lave radio", "hutton", "somafm") && _getCockpitRadio() is not null)
            chunks.Add(_queryExecutor.QueryRadioStatusReport());
        if (AiTextUtilities.ContainsAny(p, "nota", "notas", "note", "notiz", "заметк", "marcador", "marcadores", "bookmark", "signet", "lesezeichen", "закладк", "bitacora", "logbook"))
            chunks.Add(_queryExecutor.QueryBookmarksAndNotesReport(s));

        return string.Join("\n", chunks.Take(5));
    }

    private static IReadOnlyList<(string RawName, string NormName)> GetNormalizedFactions(IReadOnlyList<SystemFactionItem> factions)
    {
        if (factions.Count == 0)
            return Array.Empty<(string, string)>();
        return FactionsNormCache.GetValue(factions, static list =>
        {
            var res = new List<(string, string)>(list.Count);
            foreach (var f in list)
            {
                if (string.IsNullOrWhiteSpace(f.Name))
                    continue;
                string norm = AiTextUtilities.NormalizeVoiceMatchText(f.Name, null);
                if (norm.Length >= 3)
                    res.Add((f.Name, norm));
            }
            return res;
        });
    }

    private static IReadOnlyList<(string NormFull, string[] NormTokens)> GetNormalizedEngineers(IReadOnlyList<EngineerProgressItem> engineers)
    {
        if (engineers.Count == 0)
            return Array.Empty<(string, string[])>();
        return EngineersNormCache.GetValue(engineers, static list =>
        {
            var res = new List<(string, string[])>(list.Count);
            foreach (var e in list)
            {
                if (string.IsNullOrWhiteSpace(e.Name))
                    continue;
                string normFull = AiTextUtilities.NormalizeVoiceMatchText(e.Name, null);
                var tokens = normFull.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Where(static tok => tok.Length >= 5)
                    .ToArray();
                if (normFull.Length >= 4 || tokens.Length > 0)
                    res.Add((normFull, tokens));
            }
            return res;
        });
    }

    private static IReadOnlyList<(string NormType, string NormDest)> GetNormalizedPassengers(IReadOnlyList<PassengerItem> passengers)
    {
        if (passengers.Count == 0)
            return Array.Empty<(string, string)>();
        return PassengersNormCache.GetValue(passengers, static list =>
        {
            var res = new List<(string, string)>(list.Count);
            foreach (var pm in list)
            {
                string normType = string.IsNullOrWhiteSpace(pm.Type) ? "" : AiTextUtilities.NormalizeVoiceMatchText(pm.Type, null);
                string normDest = string.IsNullOrWhiteSpace(pm.DestinationSystem) ? "" : AiTextUtilities.NormalizeVoiceMatchText(pm.DestinationSystem, null);
                res.Add((normType, normDest));
            }
            return res;
        });
    }

    private static IReadOnlyList<NormalizedStoredShipEntry> GetNormalizedStoredShips(IReadOnlyList<StoredShipItem> storedShips)
    {
        if (storedShips.Count == 0)
            return Array.Empty<NormalizedStoredShipEntry>();
        return StoredShipsNormCache.GetValue(storedShips, static list =>
        {
            var res = new List<NormalizedStoredShipEntry>(list.Count);
            foreach (var sh in list)
            {
                string normType = string.IsNullOrWhiteSpace(sh.ShipType) ? "" : AiTextUtilities.NormalizeVoiceMatchText(sh.ShipType, null);
                string[] tokens = string.IsNullOrEmpty(normType)
                    ? Array.Empty<string>()
                    : normType.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                        .Where(static t => t.Length >= 5 && t is not ("imperial" or "federal" or "alliance" or "explorer" or "transporter" or "cruiser"))
                        .ToArray();
                string normName = string.IsNullOrWhiteSpace(sh.ShipName) ? "" : AiTextUtilities.NormalizeVoiceMatchText(sh.ShipName, null);
                string normSys = string.IsNullOrWhiteSpace(sh.StarSystem) ? "" : AiTextUtilities.NormalizeVoiceMatchText(sh.StarSystem, null);
                res.Add(new NormalizedStoredShipEntry(sh.ShipType ?? "", normType, tokens, sh.ShipName ?? "", normName, sh.StarSystem ?? "", normSys));
            }
            return res;
        });
    }

    private static string? FindMentionedStoredShipFilter(ShipState s, string normalizedPrompt)
    {
        var cachedShips = GetNormalizedStoredShips(s.StoredShips);
        // Match stored ship type (full name or distinctive normalized token >= 5 chars, e.g. "Cutter", "Anaconda")
        foreach (var sh in cachedShips)
        {
            if (sh.NormType.Length >= 4 && normalizedPrompt.Contains(sh.NormType, StringComparison.OrdinalIgnoreCase))
                return sh.ShipType;

            foreach (string token in sh.NormTypeTokens)
            {
                if (normalizedPrompt.Contains(token, StringComparison.OrdinalIgnoreCase))
                    return sh.ShipType;
            }
        }

        // Match stored ship star system when the prompt asks about ships/fleet (all 6 languages)
        if (AiTextUtilities.ContainsAny(normalizedPrompt, "nave", "ship", "vaisseau", "schiff", "корабл", "flota", "fleet", "flotte", "флот", "aparcad", "guardad", "deje", "stored", "stocke", "gelagert", "хранил", "armazen"))
        {
            foreach (var sh in cachedShips)
            {
                if (sh.NormSystem.Length >= 4 &&
                    normalizedPrompt.Contains(sh.NormSystem, StringComparison.OrdinalIgnoreCase))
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

        var cachedMarket = MarketNormCache.GetValue(items, static list =>
            list.Select(static item => new NormalizedNameEntry(
                (item.Name ?? "").Trim(),
                item.DisplayName ?? "",
                AiTextUtilities.NormalizeVoiceMatchText(item.DisplayName ?? "", null))).ToList());

        foreach (var item in cachedMarket)
        {
            if (item.NormDisplay.Length >= 4 &&
                normalizedPrompt.Contains(item.NormDisplay, StringComparison.OrdinalIgnoreCase))
                return item.DisplayName;
        }
        return null;
    }

    private static string? FindMentionedMaterialName(ShipState s, string normalizedPrompt)
    {
        foreach (var (alias, canonical) in MaterialSpanishAliases)
        {
            if (normalizedPrompt.Contains(alias, StringComparison.OrdinalIgnoreCase) &&
                s.MaterialsInventory.Any(m => m.Name.Equals(canonical, StringComparison.OrdinalIgnoreCase) ||
                                              m.DisplayName.Contains(canonical, StringComparison.OrdinalIgnoreCase)))
                return canonical;
        }

        var cachedMats = MaterialsNormCache.GetValue(s.MaterialsInventory, static list =>
            list.Select(static mat => new NormalizedNameEntry(
                (mat.Name ?? "").Trim(),
                mat.DisplayName ?? "",
                AiTextUtilities.NormalizeVoiceMatchText(mat.DisplayName ?? "", null))).ToList());

        foreach (var mat in cachedMats)
        {
            if (mat.NormDisplay.Length >= 5 &&
                normalizedPrompt.Contains(mat.NormDisplay, StringComparison.OrdinalIgnoreCase))
                return mat.DisplayName;
            if (mat.RawName.Length >= 5 &&
                normalizedPrompt.Contains(mat.RawName, StringComparison.OrdinalIgnoreCase))
                return mat.RawName;
        }

        static List<NormalizedNameEntry> BuildBackpackEntries(IReadOnlyList<BackpackItem> list) =>
            list.Select(static item => new NormalizedNameEntry(
                (item.Name ?? "").Trim(),
                item.DisplayName ?? "",
                AiTextUtilities.NormalizeVoiceMatchText(item.DisplayName ?? "", null))).ToList();

        foreach (var item in BackpackNormCache.GetValue(s.ShipLockerInventory, BuildBackpackEntries))
        {
            if (item.NormDisplay.Length >= 5 &&
                normalizedPrompt.Contains(item.NormDisplay, StringComparison.OrdinalIgnoreCase))
                return item.DisplayName;
            if (item.RawName.Length >= 5 &&
                normalizedPrompt.Contains(item.RawName, StringComparison.OrdinalIgnoreCase))
                return item.RawName;
        }

        foreach (var item in BackpackNormCache.GetValue(s.BackpackInventory, BuildBackpackEntries))
        {
            if (item.NormDisplay.Length >= 5 &&
                normalizedPrompt.Contains(item.NormDisplay, StringComparison.OrdinalIgnoreCase))
                return item.DisplayName;
            if (item.RawName.Length >= 5 &&
                normalizedPrompt.Contains(item.RawName, StringComparison.OrdinalIgnoreCase))
                return item.RawName;
        }
        return null;
    }
}
