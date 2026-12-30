// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/AiCopilot/AiCopilotLocalizer.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: 6-language localization helpers for COVAS dynamic event cues,
//              proactive LLM prompts, and action confirmation logs.
// -----------------------------------------------------------------------------

using System;

namespace HUDnopy.Services.AiCopilot;

/// <summary>
/// Provides concise 6-language (<c>en</c>, <c>es</c>, <c>fr</c>, <c>de</c>, <c>ru</c>, <c>pt</c>)
/// strings for COVAS dynamic event cues and action execution logs.
/// </summary>
internal static class AiCopilotLocalizer
{
    public static string ShortLang(string? language) => AiConfigProposalManager.ResolveShortLang(language);

    private static string Pick(string lang, string en, string es, string fr, string de, string ru, string pt) => lang switch
    {
        "es" => es,
        "fr" => fr,
        "de" => de,
        "ru" => ru,
        "pt" => pt,
        _ => en
    };

    public static string DynamicEventPrompt(string? language, string eventCue)
    {
        string l = ShortLang(language);
        return Pick(l,
            $"Recent tactical event: {eventCue} Give a brief copilot remark (1-2 sentences max, natural cockpit tone).",
            $"Evento táctico recién ocurrido: {eventCue} Da un comentario breve de copiloto (1 o 2 frases máximo, tono natural de cabina).",
            $"Événement tactique récent : {eventCue} Faites un bref commentaire de copilote (1 à 2 phrases max, ton naturel de cockpit).",
            $"Aktuelles taktisches Ereignis: {eventCue} Gib einen kurzen Copiloten-Kommentar (max. 1-2 Sätze, natürlicher Cockpit-Ton).",
            $"Недавнее тактическое событие: {eventCue} Дай краткий комментарий второго пилота (макс. 1-2 предложения, естественный тон кабины).",
            $"Evento tático recente: {eventCue} Faça um breve comentário de copiloto (1 a 2 frases no máximo, tom natural de cabine).");
    }

    public static string GenericSystemLabel(string? language) => Pick(ShortLang(language),
        "the target system", "el sistema destino", "le système cible", "das Zielsystem", "целевую систему", "o sistema de destino");

    public static string GenericPlanetLabel(string? language) => Pick(ShortLang(language),
        "a planet", "un planeta", "une planète", "einen Planeten", "планету", "um planeta");

    public static string GenericShipLabel(string? language) => Pick(ShortLang(language),
        "ship", "nave", "vaisseau", "Schiff", "корабль", "nave");

    public static string GenericCarrierLabel(string? language) => Pick(ShortLang(language),
        "Fleet Carrier", "portanaves", "porte-vaisseaux", "Flottenträger", "флотоносец", "porta-naves");

    public static string GenericPilotLabel(string? language) => Pick(ShortLang(language),
        "an unidentified pilot", "un piloto no identificado", "un pilote non identifié", "ein unbekannter Pilot", "неопознанный пилот", "um piloto não identificado");

    public static string CueHazardousStar(string? language, string target, string starClass) => Pick(ShortLang(language),
        $"Jumping to {target} with hazardous class {starClass} star.",
        $"Saltando a {target} con estrella peligrosa clase {starClass}.",
        $"Saut vers {target} avec une étoile dangereuse de classe {starClass}.",
        $"Sprung nach {target} mit gefährlichem Stern der Klasse {starClass}.",
        $"Прыжок в {target}, опасная звезда класса {starClass}.",
        $"Saltando para {target} com estrela perigosa classe {starClass}.");

    public static string CueLowFuelNonScoopable(string? language, string target, string starClass, int fuelPct) => Pick(ShortLang(language),
        $"Jumping to {target} with non-scoopable class {starClass} star and low fuel ({fuelPct}%).",
        $"Saltando a {target} con estrella no repostable clase {starClass} y combustible bajo ({fuelPct}%).",
        $"Saut vers {target} avec étoile non rechargeable classe {starClass} et carburant bas ({fuelPct}%).",
        $"Sprung nach {target} zu nicht auftankbarem Stern Klasse {starClass} bei niedrigem Treibstoff ({fuelPct}%).",
        $"Прыжок в {target} к незаправляемой звезде класса {starClass} с низким топливом ({fuelPct}%).",
        $"Saltando para {target} com estrela não reabastecível classe {starClass} e combustível baixo ({fuelPct}%).");

    public static string CueValuableScan(string? language, string body, string planetClass) => Pick(ShortLang(language),
        $"Valuable world scanned: {body} ({planetClass}).",
        $"Descubrimiento valioso escaneado: {body} ({planetClass}).",
        $"Monde précieux scanné : {body} ({planetClass}).",
        $"Wertvolle Welt gescannt: {body} ({planetClass}).",
        $"Обнаружен ценный мир: {body} ({planetClass}).",
        $"Mundo valioso escaneado: {body} ({planetClass}).");

    public static string CueWantedTarget(string? language, string ship, long bounty, bool hideCredits) => hideCredits
        ? Pick(ShortLang(language),
            $"Wanted target locked: {ship} with high bounty.",
            $"Objetivo buscado fijado: {ship} con recompensa elevada.",
            $"Cible recherchée verrouillée : {ship} avec prime élevée.",
            $"Gesuchtes Ziel erfasst: {ship} mit hohem Kopfgeld.",
            $"Захвачена разыскиваемая цель: {ship} с высокой наградой.",
            $"Alvo procurado travado: {ship} com recompensa elevada.")
        : Pick(ShortLang(language),
            $"Wanted target locked: {ship} with {bounty:N0} credits bounty.",
            $"Objetivo buscado fijado: {ship} con recompensa de {bounty:N0} créditos.",
            $"Cible recherchée verrouillée : {ship} avec une prime de {bounty:N0} crédits.",
            $"Gesuchtes Ziel erfasst: {ship} mit {bounty:N0} Credits Kopfgeld.",
            $"Захвачена разыскиваемая цель: {ship} с наградой {bounty:N0} кредитов.",
            $"Alvo procurado travado: {ship} com recompensa de {bounty:N0} créditos.");

    public static string CueWatchlistTarget(string? language, string pilot, string tag) => Pick(ShortLang(language),
        $"Watchlist alert: {pilot} tagged [{tag}] locked.",
        $"Alerta de lista de vigilancia: {pilot} [{tag}] fijado.",
        $"Alerte liste de surveillance : {pilot} [{tag}] verrouillé.",
        $"Watchlist-Alarm: {pilot} [{tag}] erfasst.",
        $"Тревога списка наблюдения: цель {pilot} [{tag}] захвачена.",
        $"Alerta da lista de vigilância: {pilot} [{tag}] travado.");

    public static string CueExobioComplete(string? language, string species) => Pick(ShortLang(language),
        $"Exobiology sample completed: {species}.",
        $"Muestra exobiológica completada: {species}.",
        $"Échantillon exobiologique terminé : {species}.",
        $"Exobiologie-Probe abgeschlossen: {species}.",
        $"Образец экзобиологии завершён: {species}.",
        $"Amostra exobiológica concluída: {species}.");

    public static string CueCanopyBreached(string? language) => Pick(ShortLang(language),
        "Emergency! Canopy breached, emergency life support active.",
        "¡Emergencia! Cabina comprometida, soporte vital activo.",
        "Urgence ! Verrière brisée, survie d'urgence active.",
        "Notfall! Cockpitscheibe gebrochen, Not-Lebenserhaltung aktiv.",
        "Тревога! Фонарь кабины повреждён, аварийное жизнеобеспечение активно.",
        "Emergência! Canopy rompido, suporte de vida de emergência ativo.");

    public static string CueUnderAttack(string? language) => Pick(ShortLang(language),
        "Ship is taking hostile fire.",
        "La nave está recibiendo fuego hostil.",
        "Le vaisseau subit des tirs hostiles.",
        "Schiff steht unter feindlichem Beschuss.",
        "Корабль под вражеским огнём.",
        "A nave está sob fogo hostil.");

    public static string CueInterdicted(string? language, bool submitted, string interdictor) => submitted
        ? Pick(ShortLang(language),
            $"Interdiction submitted against {interdictor}.",
            $"Interdicción aceptada frente a {interdictor}.",
            $"Interdiction acceptée face à {interdictor}.",
            $"Abfangen durch {interdictor} akzeptiert.",
            $"Перехват от {interdictor} принят.",
            $"Interdição aceita contra {interdictor}.")
        : Pick(ShortLang(language),
            $"Interdicted by {interdictor}.",
            $"Interdicción sufrida por {interdictor}.",
            $"Interdiction subie par {interdictor}.",
            $"Von {interdictor} abgefangen.",
            $"Вы перехвачены: {interdictor}.",
            $"Interditado por {interdictor}.");

    public static string CueCarrierJump(string? language, string carrier, string system) => Pick(ShortLang(language),
        $"{carrier} arrived in {system}.",
        $"{carrier} ha llegado a {system}.",
        $"{carrier} est arrivé dans {system}.",
        $"{carrier} ist in {system} eingetroffen.",
        $"{carrier} прибыл в {system}.",
        $"{carrier} chegou a {system}.");

    public static string CueMegashipMaintenance(string? language, string station, string windowNote) => Pick(ShortLang(language),
        $"Megaship maintenance warning at {station}: {windowNote}.",
        $"Aviso de mantenimiento en megacruzero {station}: {windowNote}.",
        $"Alerte maintenance mégavaisseau à {station} : {windowNote}.",
        $"Megaship-Wartungswarnung bei {station}: {windowNote}.",
        $"Предупреждение о техобслуживании мегакорабля {station}: {windowNote}.",
        $"Aviso de manutenção no meganave {station}: {windowNote}.");

    public static string CueThargoidHyperdiction(string? language) => Pick(ShortLang(language),
        "Warning: Thargoid signature or shutdown field detected!",
        "¡Alerta: firma Thargoide o campo de apagado detectado!",
        "Alerte : signature Thargoid ou champ de coupure détecté !",
        "Warnung: Thargoiden-Signatur oder Abschaltfeld erkannt!",
        "Тревога: обнаружена сигнатура таргоидов или поле отключения!",
        "Alerta: assinatura Thargoid ou campo de desligamento detectado!");

    public static string ActionDisabledSpansh(string? language) => Pick(ShortLang(language),
        "⚠ Spansh is disabled in Settings → Integrations.",
        "⚠ Spansh está desactivado en Ajustes → Integraciones.",
        "⚠ Spansh est désactivé dans Paramètres → Intégrations.",
        "⚠ Spansh ist in Einstellungen → Integrationen deaktiviert.",
        "⚠ Spansh отключён в Настройках → Интеграции.",
        "⚠ O Spansh está desativado em Configurações → Integrações.");

    public static string ActionRadioStopped(string? language) => Pick(ShortLang(language),
        "📻 Radio stopped.", "📻 Radio detenida.", "📻 Radio arrêtée.", "📻 Radio gestoppt.", "📻 Радио остановлено.", "📻 Rádio parado.");

    public static string ActionRadioPlaying(string? language) => Pick(ShortLang(language),
        "📻 Playing cockpit radio.", "📻 Reproduciendo radio de cabina.", "📻 Lecture de la radio de cockpit.", "📻 Cockpit-Radio läuft.", "📻 Включено радио кабины.", "📻 Reproduzindo rádio da cabine.");

    public static string ActionRadioStation(string? language, string name) => Pick(ShortLang(language),
        $"📻 Tuning {name}.", $"📻 Sintonizando {name}.", $"📻 Connexion à {name}.", $"📻 Stelle {name} ein.", $"📻 Настройка на {name}.", $"📻 Sintonizando {name}.");

    public static string ActionRadioNotFound(string? language, string query) => Pick(ShortLang(language),
        $"⚠ Station not found: {query}", $"⚠ Emisora no encontrada: {query}", $"⚠ Station introuvable : {query}", $"⚠ Sender nicht gefunden: {query}", $"⚠ Станция не найдена: {query}", $"⚠ Estação não encontrada: {query}");

    public static string ActionAlertsCleared(string? language) => Pick(ShortLang(language),
        "✓ Active alerts cleared.", "✓ Alertas activas limpiadas.", "✓ Alertes actives effacées.", "✓ Aktive Alarme gelöscht.", "✓ Активные оповещения очищены.", "✓ Alertas ativos limpos.");

    public static string ActionPipsSet(string? language, string preset) => Pick(ShortLang(language),
        $"⚡ Pips set: {preset}", $"⚡ Pips configurados: {preset}", $"⚡ Pips réglés : {preset}", $"⚡ Pips gesetzt: {preset}", $"⚡ Энергия настроена: {preset}", $"⚡ Pips configurados: {preset}");

    public static string ActionRemembered(string? language, string note) => Pick(ShortLang(language),
        $"🧠 Remembered: {note}", $"🧠 Recordado: {note}", $"🧠 Mémorisé : {note}", $"🧠 Gemerkt: {note}", $"🧠 Запомнено: {note}", $"🧠 Lembrado: {note}");

    public static string ActionForgot(string? language, string query) => Pick(ShortLang(language),
        $"🧹 Removed from memory: {query}", $"🧹 Eliminado de memoria: {query}", $"🧹 Supprimé de la mémoire : {query}", $"🧹 Aus dem Speicher entfernt: {query}", $"🧹 Удалено из памяти: {query}", $"🧹 Removido da memória: {query}");

    public static string ActionTimerSet(string? language, int minutes, string label) => Pick(ShortLang(language),
        $"⏱ Timer set: {minutes} min ({label})", $"⏱ Temporizador: {minutes} min ({label})", $"⏱ Minuteur : {minutes} min ({label})", $"⏱ Timer: {minutes} Min. ({label})", $"⏱ Таймер: {minutes} мин ({label})", $"⏱ Temporizador: {minutes} min ({label})");

    public static string ActionCommsUnavailable(string? language) => Pick(ShortLang(language),
        "⚠ Comms Hub is unavailable.", "⚠ Comms Hub no está disponible.", "⚠ Comms Hub indisponible.", "⚠ Comms Hub nicht verfügbar.", "⚠ Comms Hub недоступен.", "⚠ Comms Hub indisponível.");

    public static string ActionDiscoveryCardUnavailable(string? language) => Pick(ShortLang(language),
        "⚠ Discovery Card generator is unavailable.", "⚠ El generador de Discovery Cards no está disponible.", "⚠ Générateur de Discovery Card indisponible.", "⚠ Discovery-Card-Generator nicht verfügbar.", "⚠ Генератор Discovery Card недоступен.", "⚠ Gerador de Discovery Card indisponível.");

    public static string ActionFlightRecorderUnavailable(string? language) => Pick(ShortLang(language),
        "⚠ Flight Recorder is unavailable.", "⚠ La grabadora de vuelo no está disponible.", "⚠ Enregistreur de vol indisponible.", "⚠ Flugschreiber nicht verfügbar.", "⚠ Бортовой самописец недоступен.", "⚠ Gravador de voo indisponível.");

    public static string ActionMobilePushDisabled(string? language) => Pick(ShortLang(language),
        "⚠ Mobile Push is disabled in Settings → Integrations.",
        "⚠ Mobile Push está desactivado en Ajustes → Integraciones.",
        "⚠ Mobile Push est désactivé dans Paramètres → Intégrations.",
        "⚠ Mobile Push ist in Einstellungen → Integrationen deaktiviert.",
        "⚠ Mobile Push отключён в Настройках → Интеграции.",
        "⚠ Mobile Push está desativado em Configurações → Integrações.");

    public static string ActionMobilePushSent(string? language) => Pick(ShortLang(language),
        "📲 Mobile push notification sent.", "📲 Notificación móvil enviada.", "📲 Notification mobile envoyée.", "📲 Mobile-Push gesendet.", "📲 Push-уведомление отправлено.", "📲 Notificação móvel enviada.");

    public static string ActionIntegrationDisabled(string? language, string name) => Pick(ShortLang(language),
        $"⚠ {name} is disabled in Settings → Integrations.",
        $"⚠ {name} está desactivado en Ajustes → Integraciones.",
        $"⚠ {name} est désactivé dans Paramètres → Intégrations.",
        $"⚠ {name} ist in Einstellungen → Integrationen deaktiviert.",
        $"⚠ {name} отключён в Настройках → Интеграции.",
        $"⚠ {name} está desativado em Configurações → Integrações.");

    public static string ActionPrivacyBlocked(string? language, string what) => Pick(ShortLang(language),
        $"🛡 Blocked by Streamer Privacy: {what}.",
        $"🛡 Modo Streamer Privacy activo: {what} bloqueado.",
        $"🛡 Bloqué par Streamer Privacy : {what}.",
        $"🛡 Durch Streamer Privacy blockiert: {what}.",
        $"🛡 Заблокировано Streamer Privacy: {what}.",
        $"🛡 Bloqueado por Streamer Privacy: {what}.");

    public static string ActionHandsFreeBlocked(string? language, string actionName) => Pick(ShortLang(language),
        $"🛡 Hands-free safety: '{actionName}' blocked (use Push-to-Talk or keyboard to confirm).",
        $"🛡 Seguridad manos libres: '{actionName}' bloqueado (usa Push-to-Talk o teclado para confirmar).",
        $"🛡 Sécurité mains libres : « {actionName} » bloqué (utilisez Push-to-Talk ou le clavier).",
        $"🛡 Freisprech-Sicherheit: '{actionName}' blockiert (mit Push-to-Talk oder Tastatur bestätigen).",
        $"🛡 Безопасность без рук: '{actionName}' заблокировано (подтвердите через PTT или клавиатуру).",
        $"🛡 Segurança mãos livres: '{actionName}' bloqueado (use Push-to-Talk ou teclado para confirmar).");

    public static string ActionSpanshSearch(string? language, string target) => Pick(ShortLang(language),
        $"🛰 Searching {target} on Spansh...",
        $"🛰 Buscando {target} en Spansh...",
        $"🛰 Recherche de {target} sur Spansh...",
        $"🛰 Suche {target} auf Spansh...",
        $"🛰 Поиск {target} в Spansh...",
        $"🛰 Procurando {target} no Spansh...");

    public static string ActionSpanshRoute(string? language, string kind, string dest) => Pick(ShortLang(language),
        $"🧭 Spansh route ({kind}) → {dest} requested.",
        $"🧭 Ruta Spansh ({kind}) → {dest} solicitada.",
        $"🧭 Route Spansh ({kind}) → {dest} demandée.",
        $"🧭 Spansh-Route ({kind}) → {dest} angefordert.",
        $"🧭 Запрошен маршрут Spansh ({kind}) → {dest}.",
        $"🧭 Rota Spansh ({kind}) → {dest} solicitada.");

    public static string ActionSpanshTrade(string? language) => Pick(ShortLang(language),
        "💰 Planning trade route on Spansh...",
        "💰 Planificando ruta comercial en Spansh...",
        "💰 Planification d'une route commerciale sur Spansh...",
        "💰 Plane Handelsroute auf Spansh...",
        "💰 Планирование торгового маршрута в Spansh...",
        "💰 Planejando rota comercial no Spansh...");

    public static string ActionSpanshMining(string? language, string mineral) => Pick(ShortLang(language),
        $"⛏ Searching pristine {mineral} rings on Spansh...",
        $"⛏ Buscando anillos prístinos de {mineral} en Spansh...",
        $"⛏ Recherche d'anneaux vierges de {mineral} sur Spansh...",
        $"⛏ Suche unberührte {mineral}-Ringe auf Spansh...",
        $"⛏ Поиск нетронутых колец {mineral} в Spansh...",
        $"⛏ Procurando anéis intocados de {mineral} no Spansh...");

    public static string ActionSpanshColonisation(string? language) => Pick(ShortLang(language),
        "🏗 Searching nearest colonisation supplier on Spansh...",
        "🏗 Buscando proveedor cercano de colonización en Spansh...",
        "🏗 Recherche du fournisseur de colonisation le plus proche sur Spansh...",
        "🏗 Suche nächsten Kolonisations-Lieferanten auf Spansh...",
        "🏗 Поиск ближайшего поставщика колонизации в Spansh...",
        "🏗 Procurando fornecedor de colonização mais próximo no Spansh...");

    public static string ActionCopied(string? language, string value) => Pick(ShortLang(language),
        $"📋 Copied to clipboard: {value}",
        $"📋 Copiado al portapapeles: {value}",
        $"📋 Copié dans le presse-papiers : {value}",
        $"📋 In die Zwischenablage kopiert: {value}",
        $"📋 Скопировано в буфер обмена: {value}",
        $"📋 Copiado para a área de transferência: {value}");

    public static string ActionBookmark(string? language, string label) => Pick(ShortLang(language),
        $"📍 Surface bookmark requested: {label}",
        $"📍 Marcador de superficie solicitado: {label}",
        $"📍 Repère de surface demandé : {label}",
        $"📍 Oberflächen-Lesezeichen angefordert: {label}",
        $"📍 Запрошена метка на поверхности: {label}",
        $"📍 Marcador de superfície solicitado: {label}");

    public static string ActionSurfaceCompass(string? language, string target) => Pick(ShortLang(language),
        $"🧭 Surface compass set to: {target}",
        $"🧭 Brújula de superficie dirigida a: {target}",
        $"🧭 Boussole de surface réglée sur : {target}",
        $"🧭 Oberflächenkompass ausgerichtet auf: {target}",
        $"🧭 Компас поверхности направлен на: {target}",
        $"🧭 Bússola de superfície apontada para: {target}");

    public static string ActionExportShip(string? language, string target) => Pick(ShortLang(language),
        $"🔗 Opening ship in {target}...",
        $"🔗 Abriendo nave en {target}...",
        $"🔗 Ouverture du vaisseau dans {target}...",
        $"🔗 Öffne Schiff in {target}...",
        $"🔗 Открытие корабля в {target}...",
        $"🔗 Abrindo nave em {target}...");

    public static string ActionUiView(string? language, string view) => Pick(ShortLang(language),
        $"🖥 HUD view: {view}", $"🖥 Vista HUD: {view}", $"🖥 Vue HUD : {view}", $"🖥 HUD-Ansicht: {view}", $"🖥 Вид HUD: {view}", $"🖥 Vista HUD: {view}");

    public static string ActionHudMode(string? language, string mode) => Pick(ShortLang(language),
        $"🖥 HUD mode: {mode}", $"🖥 Modo HUD: {mode}", $"🖥 Mode HUD : {mode}", $"🖥 HUD-Modus: {mode}", $"🖥 Режим HUD: {mode}", $"🖥 Modo HUD: {mode}");

    public static string ActionWishlistAdd(string? language, string bp) => Pick(ShortLang(language),
        $"★ Blueprint added to Wishlist: {bp}",
        $"★ Plano añadido a Wishlist: {bp}",
        $"★ Plan ajouté à la Wishlist : {bp}",
        $"★ Bauplan zur Wishlist hinzugefügt: {bp}",
        $"★ Чертёж добавлен в Wishlist: {bp}",
        $"★ Projeto adicionado à Wishlist: {bp}");

    public static string ActionWishlistCleared(string? language) => Pick(ShortLang(language),
        "★ Engineering wishlist cleared.",
        "★ Lista de deseos de ingeniería vaciada.",
        "★ Liste de souhaits d'ingénierie vidée.",
        "★ Ingenieur-Wunschliste geleert.",
        "★ Список желаний инженерии очищен.",
        "★ Lista de desejos de engenharia limpa.");

    public static string ActionPipsError(string? language, string preset, string? err) => Pick(ShortLang(language),
        $"⚠ Failed setting pips ({preset}): {err}",
        $"⚠ Error configurando pips ({preset}): {err}",
        $"⚠ Échec du réglage des pips ({preset}) : {err}",
        $"⚠ Fehler beim Setzen der Pips ({preset}): {err}",
        $"⚠ Ошибка настройки энергии ({preset}): {err}",
        $"⚠ Erro ao configurar pips ({preset}): {err}");

    public static string ActionMiningFilter(string? language, string minerals, int pct) => Pick(ShortLang(language),
        $"⛏ Mining filter: {minerals} (≥{pct}%)",
        $"⛏ Filtro minería: {minerals} (≥{pct}%)",
        $"⛏ Filtre minage : {minerals} (≥{pct}%)",
        $"⛏ Mining-Filter: {minerals} (≥{pct}%)",
        $"⛏ Фильтр добычи: {minerals} (≥{pct}%)",
        $"⛏ Filtro de mineração: {minerals} (≥{pct}%)");

    public static string ActionSessionReset(string? language, bool mining) => mining
        ? Pick(ShortLang(language), "⛏ Mining session reset.", "⛏ Sesión de minería reiniciada.", "⛏ Session de minage réinitialisée.", "⛏ Mining-Sitzung zurückgesetzt.", "⛏ Сессия добычи сброшена.", "⛏ Sessão de mineração reiniciada.")
        : Pick(ShortLang(language), "⚔ Combat session reset.", "⚔ Sesión de combate reiniciada.", "⚔ Session de combat réinitialisée.", "⚔ Kampf-Sitzung zurückgesetzt.", "⚔ Боевая сессия сброшена.", "⚔ Sessão de combate reiniciada.");

    public static string ActionTritiumCalc(string? language, string lyText) => Pick(ShortLang(language),
        $"⛽ Tritium calculator updated: {lyText} LY",
        $"⛽ Calculadora de tritio actualizada: {lyText} AL",
        $"⛽ Calculateur de tritium mis à jour : {lyText} AL",
        $"⛽ Tritium-Rechner aktualisiert: {lyText} Lj",
        $"⛽ Калькулятор трития обновлён: {lyText} св. л.",
        $"⛽ Calculadora de trítio atualizada: {lyText} AL");

    public static string ActionNoteSaved(string? language, string sys) => Pick(ShortLang(language),
        $"📝 Note saved for {sys}.",
        $"📝 Nota guardada en {sys}.",
        $"📝 Note enregistrée pour {sys}.",
        $"📝 Notiz gespeichert für {sys}.",
        $"📝 Заметка сохранена для {sys}.",
        $"📝 Nota salva em {sys}.");

    public static string ActionAlertsClearedCount(string? language, int count) => Pick(ShortLang(language),
        $"🔕 Active alerts cleared ({count}).",
        $"🔕 Alertas activas limpiadas ({count}).",
        $"🔕 Alertes actives effacées ({count}).",
        $"🔕 Aktive Alarme gelöscht ({count}).",
        $"🔕 Активные оповещения очищены ({count}).",
        $"🔕 Alertas ativos limpos ({count}).");

    public static string ActionInaraOpened(string? language, string kind, string target) => Pick(ShortLang(language),
        $"🌐 Opened Inara ({kind}): {target}",
        $"🌐 Inara abierto ({kind}): {target}",
        $"🌐 Inara ouvert ({kind}) : {target}",
        $"🌐 Inara geöffnet ({kind}): {target}",
        $"🌐 Открыт Inara ({kind}): {target}",
        $"🌐 Inara aberto ({kind}): {target}");

    public static string ActionInaraError(string? language, string error) => Pick(ShortLang(language),
        $"⚠ Could not open Inara: {error}",
        $"⚠ No se pudo abrir Inara: {error}",
        $"⚠ Impossible d'ouvrir Inara : {error}",
        $"⚠ Inara konnte nicht geöffnet werden: {error}",
        $"⚠ Не удалось открыть Inara: {error}",
        $"⚠ Não foi possível abrir o Inara: {error}");

    public static string ActionInaraInvalidUrl(string? language) => Pick(ShortLang(language),
        "⚠ Invalid Inara URL.",
        "⚠ URL de Inara inválida.",
        "⚠ URL Inara invalide.",
        "⚠ Ungültige Inara-URL.",
        "⚠ Неверный URL Inara.",
        "⚠ URL do Inara inválida.");

    public static string ActionDiscordCaptureFailed(string? language) => Pick(ShortLang(language),
        "⚠ Could not capture screen for Discord.",
        "⚠ No se pudo capturar la pantalla para Discord.",
        "⚠ Impossible de capturer l'écran pour Discord.",
        "⚠ Bildschirmaufnahme für Discord fehlgeschlagen.",
        "⚠ Не удалось сделать снимок экрана для Discord.",
        "⚠ Não foi possível capturar a tela para o Discord.");

    public static string ActionDiscordNoCarrier(string? language) => Pick(ShortLang(language),
        "⚠ No Fleet Carrier data available to post to Discord.",
        "⚠ Sin datos de Fleet Carrier para publicar en Discord.",
        "⚠ Aucune donnée de porte-vaisseaux pour Discord.",
        "⚠ Keine Flottenträger-Daten für Discord vorhanden.",
        "⚠ Нет данных о флотоносце для отправки в Discord.",
        "⚠ Sem dados de Fleet Carrier para publicar no Discord.");

    public static string ActionGalnetNotFound(string? language, string param) => Pick(ShortLang(language),
        $"⚠ GalNet article #{param} not found.",
        $"⚠ Artículo GalNet #{param} no encontrado.",
        $"⚠ Article GalNet #{param} introuvable.",
        $"⚠ GalNet-Artikel #{param} nicht gefunden.",
        $"⚠ Статья GalNet #{param} не найдена.",
        $"⚠ Artigo GalNet #{param} não encontrado.");

    public static string ActionDssaNearest(string? language, string summary) => Pick(ShortLang(language),
        $"🛰 Nearest DSSA: {summary}",
        $"🛰 DSSA más cercano: {summary}",
        $"🛰 DSSA le plus proche : {summary}",
        $"🛰 Nächster DSSA: {summary}",
        $"🛰 Ближайший DSSA: {summary}",
        $"🛰 DSSA mais próximo: {summary}");

    public static string ActionGalaxyStatus(string? language, string status, string tick) => Pick(ShortLang(language),
        $"🌌 Server: {status} | BGS Tick: {tick}Z",
        $"🌌 Servidor: {status} | BGS Tick: {tick}Z",
        $"🌌 Serveur : {status} | Tick BGS : {tick}Z",
        $"🌌 Server: {status} | BGS-Tick: {tick}Z",
        $"🌌 Сервер: {status} | Тик BGS: {tick}Z",
        $"🌌 Servidor: {status} | BGS Tick: {tick}Z");

    public static string TacticalSpeakerLabel(string? language) => Pick(ShortLang(language),
        "COVAS (Tactical)",
        "COVAS (Táctico)",
        "COVAS (Tactique)",
        "COVAS (Taktisch)",
        "COVAS (Тактика)",
        "COVAS (Tático)");

    public static string ArrivalWatchedBgs(string? language, string factionsJoined) => Pick(ShortLang(language),
        $"Watched BGS factions here: {factionsJoined}",
        $"Facciones BGS vigiladas aquí: {factionsJoined}",
        $"Factions BGS surveillées ici : {factionsJoined}",
        $"Beobachtete BGS-Fraktionen hier: {factionsJoined}",
        $"Отслеживаемые фракции BGS здесь: {factionsJoined}",
        $"Facções BGS monitoradas aqui: {factionsJoined}");

    public static string ArrivalMissionsHere(string? language, int count) => Pick(ShortLang(language),
        count == 1 ? $"You have {count} mission with destination in this system" : $"You have {count} missions with destination in this system",
        count == 1 ? $"Tienes {count} misión con destino en este sistema" : $"Tienes {count} misiones con destino en este sistema",
        count == 1 ? $"Vous avez {count} mission à destination de ce système" : $"Vous avez {count} missions à destination de ce système",
        count == 1 ? $"Du hast {count} Mission mit Ziel in diesem System" : $"Du hast {count} Missionen mit Ziel in diesem System",
        $"У вас {count} миссий с назначением в этой системе",
        count == 1 ? $"Você tem {count} missão com destino neste sistema" : $"Você tem {count} missões com destino neste sistema");

    public static string ArrivalFinalDestination(string? language) => Pick(ShortLang(language),
        "Final route destination reached",
        "Destino final de ruta alcanzado",
        "Destination finale de l'itinéraire atteinte",
        "Endziel der Route erreicht",
        "Конечная точка маршрута достигнута",
        "Destino final da rota alcançado");

    public static string ProactiveZeroLimpets(string? language) => Pick(ShortLang(language),
        "Commander reminder: you have a limpet controller fitted, but zero limpets in cargo.",
        "Atención comandante: llevas controlador de drones pero cero drones en bodega.",
        "Rappel commandant : vous avez un contrôleur de drones mais zéro drone en soute.",
        "Hinweis Commander: Drohnensteuerung installiert, aber null Drohnen im Frachtraum.",
        "Напоминание, командир: установлен контроллер дронов, но в трюме ноль дронов.",
        "Lembrete comandante: você tem controlador de drones equipado, mas zero drones na carga.");

    public static string UnknownHostile(string? language) => Pick(ShortLang(language),
        "unknown hostile",
        "hostil desconocido",
        "hostile inconnu",
        "unbekannter Feind",
        "неизвестный противник",
        "hostil desconhecido");

    public static string ProactiveInterdiction(string? language, bool isPlayer, string who) => Pick(ShortLang(language),
        $"Interdiction alert: {(isPlayer ? "human commander " : "")}{who}.",
        $"Alerta de interdicción: {(isPlayer ? "comandante humano " : "")}{who}.",
        $"Alerte d'interdiction : {(isPlayer ? "commandant humain " : "")}{who}.",
        $"Abfangalarm: {(isPlayer ? "menschlicher Commander " : "")}{who}.",
        $"Тревога перехвата: {(isPlayer ? "командир " : "")}{who}.",
        $"Alerta de interdição: {(isPlayer ? "comandante humano " : "")}{who}.");

    public static string DockedMissionsReminder(string? language, int count) => Pick(ShortLang(language),
        count == 1 ? $"{count} mission in this system" : $"{count} missions in this system",
        count == 1 ? $"{count} misión en este sistema" : $"{count} misiones en este sistema",
        count == 1 ? $"{count} mission dans ce système" : $"{count} missions dans ce système",
        count == 1 ? $"{count} Mission in diesem System" : $"{count} Missionen in diesem System",
        $"миссий в этой системе: {count}",
        count == 1 ? $"{count} missão neste sistema" : $"{count} missões neste sistema");

    public static string DockedUnsoldDataReminder(string? language, string formattedCredits) => Pick(ShortLang(language),
        $"{formattedCredits} credits in unsold exploration data",
        $"{formattedCredits} créditos en datos sin vender",
        $"{formattedCredits} crédits en données d'exploration non vendues",
        $"{formattedCredits} Credits an unverkauften Erkundungsdaten",
        $"{formattedCredits} кредитов в непроданных исследовательских данных",
        $"{formattedCredits} créditos em dados de exploração não vendidos");

    public static string DockedBountiesReminder(string? language, string formattedCredits) => Pick(ShortLang(language),
        $"{formattedCredits} credits in bounties",
        $"{formattedCredits} créditos en recompensas",
        $"{formattedCredits} crédits en primes",
        $"{formattedCredits} Credits an Kopfgeldern",
        $"{formattedCredits} кредитов в наградах за поимку",
        $"{formattedCredits} créditos em recompensas");

    public static string DockedSummary(string? language, string station, string remindersJoined) => Pick(ShortLang(language),
        $"Docked at {station}. Reminder: {remindersJoined}.",
        $"Atracado en {station}. Recordatorio: {remindersJoined}.",
        $"Arrimé à {station}. Rappel : {remindersJoined}.",
        $"Angedockt an {station}. Hinweis: {remindersJoined}.",
        $"Стыковка на {station}. Напоминание: {remindersJoined}.",
        $"Atracado em {station}. Lembrete: {remindersJoined}.");

    public static string FssWorthMappingSuffix(string? language, string bodiesJoined) => Pick(ShortLang(language),
        $" Worth mapping: {bodiesJoined}.",
        $" Destacados para mapear: {bodiesJoined}.",
        $" À cartographier : {bodiesJoined}.",
        $" Lohnend zu kartieren: {bodiesJoined}.",
        $" Стоит просканировать: {bodiesJoined}.",
        $" Vale mapear: {bodiesJoined}.");

    public static string FssScanComplete(string? language, int bodyCount, string? formattedCredits, string valuableSuffix) =>
        string.IsNullOrEmpty(formattedCredits)
            ? Pick(ShortLang(language),
                $"Full system scan complete: {bodyCount} bodies.{valuableSuffix}",
                $"Escaneo completo de {bodyCount} cuerpos.{valuableSuffix}",
                $"Scan complet du système : {bodyCount} corps.{valuableSuffix}",
                $"Vollständiger Systemscan: {bodyCount} Körper.{valuableSuffix}",
                $"Полное сканирование системы: {bodyCount} тел.{valuableSuffix}",
                $"Escaneamento completo: {bodyCount} corpos.{valuableSuffix}")
            : Pick(ShortLang(language),
                $"Full system scan complete: {bodyCount} bodies, estimated {formattedCredits} credits.{valuableSuffix}",
                $"Escaneo completo de {bodyCount} cuerpos. Valor estimado: {formattedCredits} créditos.{valuableSuffix}",
                $"Scan complet du système : {bodyCount} corps, valeur estimée {formattedCredits} crédits.{valuableSuffix}",
                $"Vollständiger Systemscan: {bodyCount} Körper, geschätzt {formattedCredits} Credits.{valuableSuffix}",
                $"Полное сканирование системы: {bodyCount} тел, оценка {formattedCredits} кредитов.{valuableSuffix}",
                $"Escaneamento completo: {bodyCount} corpos, estimado em {formattedCredits} créditos.{valuableSuffix}");

    public static string SaaBioSignals(string? language, string body, int bioCount) => Pick(ShortLang(language),
        bioCount == 1
            ? $"Surface scan on {body}: {bioCount} biological signal detected."
            : $"Surface scan on {body}: {bioCount} biological signals detected.",
        bioCount == 1
            ? $"Escaneo superficial en {body}: {bioCount} señal biológica detectada."
            : $"Escaneo superficial en {body}: {bioCount} señales biológicas detectadas.",
        bioCount == 1
            ? $"Scan de surface sur {body} : {bioCount} signal biologique détecté."
            : $"Scan de surface sur {body} : {bioCount} signaux biologiques détectés.",
        bioCount == 1
            ? $"Oberflächenscan auf {body}: {bioCount} biologisches Signal erkannt."
            : $"Oberflächenscan auf {body}: {bioCount} biologische Signale erkannt.",
        $"Сканирование поверхности {body}: обнаружено биологических сигналов: {bioCount}.",
        bioCount == 1
            ? $"Escaneamento de superfície em {body}: {bioCount} sinal biológico detectado."
            : $"Escaneamento de superfície em {body}: {bioCount} sinais biológicos detectados.");
}
