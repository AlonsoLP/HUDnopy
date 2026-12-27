// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Services/AiCopilot/CadetTutorService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in Zero-LLM New Commander coaching service emitting concise
//              two-sentence explanations once per milestone per commander FID.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using HUDnopy.Localization;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Explains core Elite Dangerous cockpit events once per milestone per commander FID using
/// curated 6-language Zero-LLM tips (0 tokens, 0 external network calls).
/// </summary>
public sealed class CadetTutorService : ICommanderScopedService, IDisposable
{
    public const string FileName = "cadet-milestones.json";
    public const int TotalMilestonesCatalog = 16;
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly FrozenSet<string> ValidMilestoneIds = new[]
    {
        "first-undock", "first-fsd-jump", "first-fuel-scoop", "first-overheat",
        "first-interdiction", "first-high-g", "first-shields-down", "first-hull-damage",
        "first-fss-scan", "first-dss-map", "first-docking-granted", "first-docked",
        "first-crime", "first-canopy-breach", "first-srv-deploy", "first-low-fuel"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private sealed record CadetStateRecord(
        HashSet<string> CompletedIds,
        List<CadetMilestoneTip> RecentTips);

    private readonly ConfigService _configService;
    private readonly EliteFileWatcherService _fileWatcher;
    private readonly GameEventHub _gameEvents;
    private readonly Lock _syncLock = new();
    private readonly Lock _ioLock = new();

    private readonly HashSet<string> _completed = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<CadetMilestoneTip> _recentTips = new();
    private string _storagePath;
    private int _lowFuelNotifiedThisFlight;
    private int _disposed;

    public event Action? Changed;
    public event Action<CadetMilestoneTip>? TipTriggered;

    public CadetTutorService(
        ConfigService configService,
        EliteFileWatcherService fileWatcher,
        GameEventHub gameEvents,
        string? storageDirectory = null)
    {
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _fileWatcher = fileWatcher ?? throw new ArgumentNullException(nameof(fileWatcher));
        _gameEvents = gameEvents ?? throw new ArgumentNullException(nameof(gameEvents));
        _storagePath = string.IsNullOrWhiteSpace(storageDirectory)
            ? HttpClientHeaderDefaults.GetRoamingDataPath(FileName)
            : Path.Combine(Path.GetFullPath(storageDirectory.Trim()), FileName);

        LoadFromDisk();
        _fileWatcher.StateUpdated += OnShipStateUpdated;
        _gameEvents.JournalEventReceived += OnJournalEventReceived;
    }

    public void SwitchCommanderDirectory(string? commanderDirectory, bool isInitialAdoption = false)
    {
        if (Volatile.Read(ref _disposed) != 0 || string.IsNullOrWhiteSpace(commanderDirectory))
            return;

        string targetPath = Path.Combine(Path.GetFullPath(commanderDirectory.Trim()), FileName);
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string currentPath;
        lock (_syncLock)
            currentPath = _storagePath;
        if (string.Equals(currentPath, targetPath, pathComparison))
            return;

        CadetStateRecord? adoptSnapshot = null;
        lock (_ioLock)
        {
            lock (_syncLock)
                currentPath = _storagePath;
            if (string.Equals(currentPath, targetPath, pathComparison))
                return;

            bool exists = File.Exists(targetPath);
            var loaded = exists ? ReadFromDiskUnsafe(targetPath) : null;
            lock (_syncLock)
            {
                _storagePath = targetPath;
                if (loaded is not null)
                {
                    ApplyLoadedStateLocked(loaded);
                    if (!isInitialAdoption)
                        Interlocked.Exchange(ref _lowFuelNotifiedThisFlight, 0);
                }
                else if (!exists && isInitialAdoption && _completed.Count > 0)
                {
                    adoptSnapshot = new CadetStateRecord(_completed.ToHashSet(StringComparer.OrdinalIgnoreCase), _recentTips.ToList());
                }
                else if (!isInitialAdoption)
                {
                    _completed.Clear();
                    _recentTips.Clear();
                    Interlocked.Exchange(ref _lowFuelNotifiedThisFlight, 0);
                }
            }

            if (adoptSnapshot is not null)
            {
                try
                {
                    string jsonToAdopt = JsonSerializer.Serialize(adoptSnapshot, JsonOptions);
                    WriteToDiskUnsafe(targetPath, jsonToAdopt);
                }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("CadetTutor", $"Failed adopting milestones: {ex.Message}"); }
            }
        }

        InvokeChangedSafe();
    }

    public CadetTutorSnapshot SetSettings(bool? enabled = null, bool? speakTts = null)
    {
        lock (ConfigService.StateSyncRoot)
        {
            if (enabled.HasValue)
                _configService.Current.EnableCadetTutorMode = enabled.Value;
            if (speakTts.HasValue)
                _configService.Current.CadetTutorSpeakTts = speakTts.Value;
        }
        _configService.Save();
        InvokeChangedSafe();
        return GetSnapshot();
    }

    public CadetTutorSnapshot ResetMilestones()
    {
        lock (_ioLock)
        {
            string path;
            lock (_syncLock)
            {
                _completed.Clear();
                _recentTips.Clear();
                Interlocked.Exchange(ref _lowFuelNotifiedThisFlight, 0);
                path = _storagePath;
            }

            string json = JsonSerializer.Serialize(new CadetStateRecord(new HashSet<string>(StringComparer.OrdinalIgnoreCase), new List<CadetMilestoneTip>()), JsonOptions);
            WriteToDiskUnsafe(path, json);
        }
        InvokeChangedSafe();
        return GetSnapshot();
    }

    public CadetTutorSnapshot GetSnapshot(string? language = null)
    {
        bool enabled;
        bool speakTts;
        string cfgLang;
        lock (ConfigService.StateSyncRoot)
        {
            enabled = _configService.Current.EnableCadetTutorMode;
            speakTts = _configService.Current.CadetTutorSpeakTts;
            cfgLang = _configService.Current.InterfaceLanguage;
        }

        string lang = !string.IsNullOrWhiteSpace(language) ? language : cfgLang;
        var ops = OperationsTranslations.ForLanguage(lang);

        int count;
        List<CadetMilestoneTip> tips;
        lock (_syncLock)
        {
            count = _completed.Count;
            tips = _recentTips.ToList();
        }

        var localizedTips = tips
            .Select(t =>
            {
                var (title, explanation) = ResolveLocalizedTip(t.MilestoneId, lang);
                return t with { Title = title, Explanation = explanation };
            })
            .ToList();
        CadetMilestoneTip? latest = localizedTips.Count > 0 ? localizedTips[0] : null;
        string badge = enabled
            ? (ops.TryGetValue("cadetActiveBadge", out var ab) ? ab : "CADET ON")
            : (ops.TryGetValue("cadetOffBadge", out var ob) ? ob : "OFF");

        string fmt = ops.TryGetValue("cadetSummaryFmt", out var sf)
            ? sf
            : "{0} · {1}/{2} flight milestones explained";
        string summary = string.Format(CultureInfo.InvariantCulture, fmt, badge, count, TotalMilestonesCatalog);

        return new CadetTutorSnapshot(
            Enabled: enabled,
            SpeakTts: speakTts,
            CompletedCount: count,
            TotalMilestones: TotalMilestonesCatalog,
            LatestTipTitle: latest?.Title ?? "",
            LatestTipText: latest?.Explanation ?? "",
            StatusBadge: badge,
            Summary: summary,
            RecentTips: localizedTips);
    }

    private void OnShipStateUpdated(ShipState state)
    {
        if (Volatile.Read(ref _disposed) != 0 || state is null || _fileWatcher.IsReplayMode || !state.HasStatusTelemetry)
            return;

        bool enabled;
        lock (ConfigService.StateSyncRoot)
            enabled = _configService.Current.EnableCadetTutorMode;
        if (!enabled)
            return;

        if (state.Docked)
            Interlocked.Exchange(ref _lowFuelNotifiedThisFlight, 0);

        if (state.InMainShip && state.HasFuelTelemetry && state.HasFuelCapacity && state.FuelMax > 0)
        {
            double pct = (state.FuelMain + state.FuelReservoir) / state.FuelMax * 100.0;
            if (double.IsFinite(pct) && pct <= 20.0 && Interlocked.CompareExchange(ref _lowFuelNotifiedThisFlight, 1, 0) == 0)
                TryTriggerMilestone("first-low-fuel", DateTimeOffset.UtcNow);
        }

        if (state.ApproachBodyGravityG is double approachG && double.IsFinite(approachG) && approachG >= 1.5)
            TryTriggerMilestone("first-high-g", DateTimeOffset.UtcNow);
    }

    private void OnJournalEventReceived(GameJournalEvent ev)
    {
        if (Volatile.Read(ref _disposed) != 0 || ev.IsHistorical || ev.IsReplay || _fileWatcher.IsReplayMode)
            return;

        bool enabled;
        lock (ConfigService.StateSyncRoot)
            enabled = _configService.Current.EnableCadetTutorMode;
        if (!enabled)
            return;

        bool hasDataObject = ev.Data.ValueKind == JsonValueKind.Object;
        string? milestone = ev.EventType switch
        {
            "Undocked" => "first-undock",
            "FSDJump" => "first-fsd-jump",
            "FuelScoop" => "first-fuel-scoop",
            "HeatWarning" => "first-overheat",
            "Interdicted" => "first-interdiction",
            "ShieldState" when hasDataObject && ev.Data.TryGetProperty("ShieldsUp", out var su) && su.ValueKind == JsonValueKind.False => "first-shields-down",
            "HullDamage" when !IsNonMainShipHullDamage(ev.Data) => "first-hull-damage",
            "FSSDiscoveryScan" => "first-fss-scan",
            "SAAScanComplete" => "first-dss-map",
            "DockingGranted" => "first-docking-granted",
            "Docked" => "first-docked",
            "CommitCrime" => "first-crime",
            "CockpitBreached" => "first-canopy-breach",
            "LaunchSRV" => "first-srv-deploy",
            "ApproachBody" => "first-high-g-check",
            _ => null
        };

        if (milestone == "first-high-g-check")
        {
            if (hasDataObject &&
                ev.Data.TryGetProperty("SurfaceGravity", out var sg) &&
                sg.ValueKind == JsonValueKind.Number &&
                sg.TryGetDouble(out double gMs2) &&
                double.IsFinite(gMs2) &&
                (gMs2 / 9.81) >= 1.5)
                TryTriggerMilestone("first-high-g", ev.Timestamp);
            return;
        }

        if (milestone is not null)
            TryTriggerMilestone(milestone, ev.Timestamp);
    }

    private static bool IsNonMainShipHullDamage(JsonElement data) =>
        data.ValueKind == JsonValueKind.Object &&
        ((data.TryGetProperty("Fighter", out var fighterProp) && fighterProp.ValueKind == JsonValueKind.True) ||
         (data.TryGetProperty("PlayerPilot", out var pilotProp) && pilotProp.ValueKind == JsonValueKind.False));

    private void TryTriggerMilestone(string milestoneId, DateTimeOffset ts)
    {
        if (!ValidMilestoneIds.Contains(milestoneId))
            return;

        // Fast-path check before acquiring ConfigService.StateSyncRoot or allocating localized tips.
        lock (_syncLock)
        {
            if (_completed.Contains(milestoneId))
                return;
        }

        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;

        var (title, body) = ResolveLocalizedTip(milestoneId, lang);
        var tip = new CadetMilestoneTip(milestoneId, title, body, ts);

        bool triggered = false;
        lock (_ioLock)
        {
            string pathToSave;
            CadetStateRecord snapshot;
            lock (_syncLock)
            {
                if (!_completed.Add(milestoneId))
                    return;
                _recentTips.Insert(0, tip);
                if (_recentTips.Count > 20)
                    _recentTips.RemoveRange(20, _recentTips.Count - 20);
                pathToSave = _storagePath;
                snapshot = new CadetStateRecord(_completed.ToHashSet(StringComparer.OrdinalIgnoreCase), _recentTips.ToList());
                triggered = true;
            }

            string jsonToSave = JsonSerializer.Serialize(snapshot, JsonOptions);
            WriteToDiskUnsafe(pathToSave, jsonToSave);
        }

        if (triggered)
        {
            InvokeTipTriggeredSafe(tip);
            InvokeChangedSafe();
        }
    }

    private static (string Title, string Explanation) ResolveLocalizedTip(string id, string lang)
    {
        string l = (lang ?? "en-GB").ToLowerInvariant();
        if (l.StartsWith("es")) return GetTipEs(id);
        if (l.StartsWith("fr")) return GetTipFr(id);
        if (l.StartsWith("de")) return GetTipDe(id);
        if (l.StartsWith("ru")) return GetTipRu(id);
        if (l.StartsWith("pt")) return GetTipPt(id);
        return GetTipEn(id);
    }

    private static (string, string) GetTipEn(string id) => id switch
    {
        "first-undock" => ("First Undock", "Retract landing gear as soon as you clear the pad and keep speed under 100 m/s inside the mailslot. Watch radar hollow triangles—those are other Commanders."),
        "first-fsd-jump" => ("First Hyperspace Jump", "Zero your throttle during the countdown so you do not fly into the arrival star. Check whether the next star is class K, G, B, F, O, A, or M for fuel scooping."),
        "first-fuel-scoop" => ("Solar Fuel Scooping", "Orbit the star in the green/orange zone while watching heat stay under 65%. Pull up when full before engaging FSD."),
        "first-overheat" => ("Thermal Overheat", "Your ship temperature exceeded 100% and modules are taking heat damage. Fire a heatsink or move away from the star immediately."),
        "first-interdiction" => ("Interdiction Alert", "Steer smoothly toward the blue Escape Vector or throttle to zero to submit with a faster FSD cooldown. Once dropped, put 4 pips to SYS and high-wake to another star."),
        "first-high-g" => ("High-Gravity Approach", "Gravity here exceeds 1.5 G, so your vertical thrusters have less margin to brake. Keep pitch near horizontal, descend slowly, and avoid boosting downward."),
        "first-shields-down" => ("Shields Collapsed", "Your shields are offline and incoming fire now hits your hull directly. Put 4 pips to ENG and high-wake away or pop a Shield Cell before collapse next time."),
        "first-hull-damage" => ("Hull Integrity Hit", "Your hull is taking direct damage without shield protection. Watch vital modules like Thrusters and Canopy, and check your nearest repair station."),
        "first-fss-scan" => ("Full Spectrum Scanner", "Honk with the Discovery Scanner, then zero throttle in Supercruise to open FSS and tune frequencies for valuable worlds."),
        "first-dss-map" => ("Surface Mapping Complete", "Achieving the efficiency target grants a bonus payout on Terraforming candidates and Earth-like Worlds. Blue biological overlays highlight organic landing spots."),
        "first-docking-granted" => ("Docking Bay Assigned", "Use the HUD compass and pad locator diagram to line up with your bay number and green entrance lights. Remember to deploy landing gear above your pad."),
        "first-docked" => ("Safely Docked", "Refuel, restock limpets, and sell Cartography/Exobiology data before logging off or risking hazardous combat. Remember Repair All skips Ship Integrity in Advanced Maintenance."),
        "first-crime" => ("Bounty / Notoriety Incurred", "You committed a jurisdiction offense; avoid station security scans until cleared. Fines and bounties with 0 Notoriety can be paid safely at an Interstellar Factor."),
        "first-canopy-breach" => ("Canopy Breached", "Life support is now running on emergency oxygen reserves. Synthesize oxygen refills via Right Panel if needed and head straight for the nearest station."),
        "first-srv-deploy" => ("First SRV Deployment", "Transfer pips to ENG/SYS for steep terrain and remember Handbrake before boarding back under the cargo hatch. Dismiss your ship if a threat approaches."),
        _ => ("Fuel Reserve Warning", "Your main tank dropped below 20%. Target a scoopable KGBFOAM star or nearby station immediately—or call the Fuel Rats before running dry.")
    };

    private static (string, string) GetTipEs(string id) => id switch
    {
        "first-undock" => ("Primer Despegue", "Recoge el tren de aterrizaje al salir de la plataforma y mantén la velocidad bajo 100 m/s en la esclusa. Los triángulos huecos del radar son otros comandantes."),
        "first-fsd-jump" => ("Primer Salto Hiperespacial", "Pon gases a cero durante la cuenta atrás para no chocar contra la estrella al llegar. Comprueba si la estrella es tipo KGBFOAM para poder repostar."),
        "first-fuel-scoop" => ("Primer Repostaje Solar", "Orbita la estrella manteniendo el calor por debajo del 65%. Aléjate de la estrella antes de cargar el motor de distorsión."),
        "first-overheat" => ("Sobrecalentamiento", "La nave superó el 100% de temperatura y los módulos sufren daño térmico. Lanza un disipador térmico o aléjate del sol de inmediato."),
        "first-interdiction" => ("Primera Interdicción", "Sigue el vector de escape azul o pon gases a cero para someterte con menor recarga FSD. Al salir, pon 4 pips a escudos (SYS) y salta a otro sistema."),
        "first-high-g" => ("Aproximación Alta Gravedad", "La gravedad supera 1,5 G y los propulsores frenan más despacio. Mantén el morro nivelado y evita usar el turbo apuntando al suelo."),
        "first-shields-down" => ("Escudos Caídos", "Tus escudos han caído y el casco recibe daño directo. Pon 4 pips en motores (ENG) y salta a otro sistema para recuperarlos."),
        "first-hull-damage" => ("Daño en el Casco", "Tu casco está sufriendo impactos directos. Vigila el estado de la carlinga y los propulsores y busca una estación de reparación."),
        "first-fss-scan" => ("Escáner Espectro Completo", "Usa el escáner de descubrimiento y reduce velocidad a cero en supercrucero para sintonizar planetas valiosos en el FSS."),
        "first-dss-map" => ("Mapeo Superficial Completo", "Cumplir el objetivo de sondas da bonificación extra en mundos terraformables y tipo Tierra. Los tonos azules muestran dónde aterrizar para exobiología."),
        "first-docking-granted" => ("Pista Asignada", "Usa el localizador de pistas para orientarte por la esfera horaria al cruzar la esclusa por el lado verde. Despliega el tren antes de posarte."),
        "first-docked" => ("Atraque Completado", "Reposta combustible, recarga drones y vende tus datos antes de arriesgarte. Recuerda que 'Repair All' no repara la Integridad en Mantenimiento Avanzado."),
        "first-crime" => ("Multa o Recompensa", "Has cometido una infracción en esta jurisdicción; evita escaneos policiales. Cuando tu Notoriety sea 0 podrás limpiar multas en un Interstellar Factor."),
        "first-canopy-breach" => ("Carlinga Rota", "El soporte vital tira del oxígeno de emergencia. Puedes sintetizar recargas de O2 en el panel derecho mientras vuelas a una estación."),
        "first-srv-deploy" => ("Primer Despliegue SRV", "Usa el freno de mano bajo la compuerta de carga para embarcar. Si hay peligro en superficie, ordena despegar a tu nave."),
        _ => ("Reserva de Combustible", "Tu depósito principal ha bajado del 20%. Busca ya una estrella KGBFOAM o estación con repostaje; si te quedas seco, llama a Fuel Rats.")
    };

    private static (string, string) GetTipFr(string id) => id switch
    {
        "first-undock" => ("Premier Décollage", "Rentrez le train après la plateforme et restez sous 100 m/s dans le sas. Les triangles creux sur le radar indiquent d'autres commandants."),
        "first-fsd-jump" => ("Premier Saut Hyperespace", "Mettez les gaz à zéro pendant le décompte pour éviter l'étoile à l'arrivée. Vérifiez si l'étoile est de classe KGBFOAM pour recharger."),
        "first-fuel-scoop" => ("Puisage Solaire", "Orbite autour de l'étoile dans la zone sûre en gardant la chaleur sous 65%. Éloignez-vous avant de charger le réacteur FSD."),
        "first-overheat" => ("Surchauffe Thermique", "La température du vaisseau dépasse 100% et endommage les modules. Lancez un dissipateur thermique ou éloignez-vous de l'étoile."),
        "first-interdiction" => ("Alerte d'Interdiction", "Suivez le vecteur d'évasion bleu ou coupez les gaz pour soumettre le FSD plus vite. Ensuite, mettez 4 pips en SYS et sautez vers une autre étoile."),
        "first-high-g" => ("Approche Haute Gravité", "La gravité dépasse 1,5 G et les propulseurs freinent plus lentement. Gardez le nez horizontal et évitez de booster vers le sol."),
        "first-shields-down" => ("Boucliers Hors Ligne", "Vos boucliers sont tombés et la coque subit des dégâts directs. Mettez 4 pips en ENG et effectuez un saut de fuite vers une autre étoile."),
        "first-hull-damage" => ("Dégâts de Coque", "Votre coque subit des impacts directs sans protection. Surveillez les propulseurs et la verrière, et rejoignez une station de réparation."),
        "first-fss-scan" => ("Scanner Spectre Complet", "Activez le scanner de découverte puis coupez les gaz en super-navigation pour syntoniser les planètes précieuses dans le FSS."),
        "first-dss-map" => ("Cartographie Terminée", "Respecter l'objectif d'efficacité offre un bonus sur les mondes terraformables et terrestres. Les zones bleues signalent la vie biologique."),
        "first-docking-granted" => ("Plateforme Assignée", "Utilisez le compas et le schéma horaire pour vous aligner côté feu vert du sas. N'oubliez pas de sortir le train avant de vous poser."),
        "first-docked" => ("Appontage Réussi", "Faites le plein, rechargez vos drones et vendez vos données d'exploration avant tout risque. Repair All ne répare pas l'intégrité structurelle."),
        "first-crime" => ("Infraction / Prime", "Vous avez commis une infraction dans cette juridiction ; évitez les scans de sécurité. Les amendes à notoriété 0 se paient chez un Interstellar Factor."),
        "first-canopy-breach" => ("Verrière Brisée", "Le support de vie consomme l'oxygène d'urgence. Synthétisez des recharges d'O2 dans le panneau droit et foncez vers la station la plus proche."),
        "first-srv-deploy" => ("Premier Déploiement SRV", "Mettez le frein à main sous la soute pour rembarquer. Renvoyez le vaisseau en orbite si une menace approche au sol."),
        _ => ("Alerte Réserve Carburant", "Votre réservoir principal passe sous les 20%. Ciblez aussitôt une étoile KGBFOAM ou une station — ou appelez les Fuel Rats.")
    };

    private static (string, string) GetTipDe(string id) => id switch
    {
        "first-undock" => ("Erster Abdock-Vorgang", "Fahrwerk einziehen und unter 100 m/s durch die Schleuse fliegen. Hohle Dreiecke auf dem Radar sind andere Kommandanten."),
        "first-fsd-jump" => ("Erster Hyperraumsprung", "Schub beim Countdown auf null setzen, um nicht in den Stern zu fliegen. KGBFOAM-Sterne erlauben Treibstoffaufnahme."),
        "first-fuel-scoop" => ("Treibstoffsammler Aktiv", "Umkreisen Sie den Stern bei unter 65% Hitze in der grünen Zone. Ziehen Sie vor dem FSD-Aufladen vom Stern weg."),
        "first-overheat" => ("Thermische Überhitzung", "Die Schifftemperatur übersteigt 100% und beschädigt Module. Zünden Sie einen Kühlkörper oder entfernen Sie sich sofort vom Stern."),
        "first-interdiction" => ("Abfang-Warnung", "Steuern Sie auf den blauen Fluchtvektor oder setzen Sie den Schub auf null für kürzere FSD-Abklingzeit. Dann 4 Pips auf SYS und High-Wake."),
        "first-high-g" => ("Anflug Hohe Schwerkraft", "Die Schwerkraft liegt über 1,5 G, sodass vertikale Düsen schwächer bremsen. Bleiben Sie waagerecht und vermeiden Sie Boost nach unten."),
        "first-shields-down" => ("Schilde Ausgefallen", "Ihre Schilde sind offline und Treffer schädigen direkt die Hülle. Setzen Sie 4 Pips auf ENG und springen Sie in ein anderes System."),
        "first-hull-damage" => ("Hüllenschaden", "Die Hülle nimmt ohne Schildschutz direkten Schaden. Behalten Sie Triebwerke sowie Kanzel im Blick und suchen Sie eine Reparaturstation."),
        "first-fss-scan" => ("Voll-Spektrum-Scanner", "Nutzen Sie den Aufklärungsscanner, stellen Sie im Supercruise den Schub auf null und stimmen Sie lohnende Welten im FSS ab."),
        "first-dss-map" => ("Oberflächenscan Komplett", "Das Effizienzziel bringt einen Kreditbonus bei erdähnlichen und terraformierbaren Welten. Blaue Bereiche zeigen biologische Signale."),
        "first-docking-granted" => ("Landeplatz Zugewiesen", "Nutzen Sie Kompass und Landeplatz-Uhr und fliegen Sie auf der grünen Seite durch die Schleuse. Vergessen Sie nicht das Fahrwerk."),
        "first-docked" => ("Sicher Angedockt", "Tanken Sie auf, füllen Sie Drohnen nach und verkaufen Sie Erkundungsdaten. 'Repair All' repariert keine Schiffs-Integrität."),
        "first-crime" => ("Kopfgeld / Strafe Erhalten", "Sie haben ein Vergehen begangen; meiden Sie Polizeiscans. Bei Notoriety 0 lassen sich Strafen sicher beim Interstellar Factor begleichen."),
        "first-canopy-breach" => ("Kanzel Durchbrochen", "Die Lebenserhaltung nutzt nun Notfall-Sauerstoff. Synthetisieren Sie bei Bedarf O2 im rechten Panel und fliegen Sie zur nächsten Station."),
        "first-srv-deploy" => ("Erster SRV-Einsatz", "Aktivieren Sie unter der Ladeluke die Handbremse zum Einsteigen. Schicken Sie das Schiff bei Gefahr am Boden in den Orbit."),
        _ => ("Treibstoff-Warnung", "Ihr Haupttank liegt unter 20%. Wählen Sie sofort einen KGBFOAM-Stern oder eine Station — oder rufen Sie rechtzeitig die Fuel Rats.")
    };

    private static (string, string) GetTipRu(string id) => id switch
    {
        "first-undock" => ("Первый взлёт", "Уберите шасси после площадки и держите скорость ниже 100 м/с в шлюзе. Пустые треугольники на радаре — другие командиры."),
        "first-fsd-jump" => ("Первый гиперпрыжок", "Сбросьте тягу на ноль во время отсчёта, чтобы не врезаться в звезду. Звёзды класса KGBFOAM подходят для заправки."),
        "first-fuel-scoop" => ("Солнечная дозаправка", "Облетайте звезду в зелёной зоне, удерживая нагрев ниже 65%. Перед зарядкой FSD отойдите от звезды."),
        "first-overheat" => ("Термический перегрев", "Температура превысила 100%, модули получают тепловой урон. Сбросьте теплоотвод или немедленно отверните от звезды."),
        "first-interdiction" => ("Предупреждение о перехвате", "Держите курс на синий вектор ухода или сбросьте тягу в ноль для быстрого остывания FSD. После выхода дайте 4 пипки в SYS и уходите хай-вейком."),
        "first-high-g" => ("Посадка при высокой гравитации", "Гравитация выше 1,5 G снижает запас тяги вертикальных двигателей. Держите нос горизонтально и не используйте форсаж вниз."),
        "first-shields-down" => ("Щиты отключены", "Щиты упали, и огонь идёт прямо по корпусу. Переведите 4 пипки в ENG и совершите прыжок в другую систему."),
        "first-hull-damage" => ("Повреждение корпуса", "Корпус получает прямой урон без щитов. Следите за двигателями и фонарём кабины, направляйтесь на ближайшую станцию ремонта."),
        "first-fss-scan" => ("Полный спектральный сканер", "Просканируйте систему импульсом, сбросьте тягу в суперкруизе и настройте FSS на ценные планеты."),
        "first-dss-map" => ("Картографирование завершено", "Бонус эффективности увеличивает выплату за землеподобные и терраформируемые миры. Синие зоны отмечают места для экзобиологии."),
        "first-docking-granted" => ("Назначена площадка", "Ориентируйтесь по компасу и схеме площадок, заходя в шлюз со стороны зелёных огней. Не забудьте выпустить шасси перед посадкой."),
        "first-docked" => ("Успешная стыковка", "Пополните топливо и дроны, продайте данные картографии и экзобиологии. Общий ремонт не восстанавливает структурную целостность."),
        "first-crime" => ("Назначен штраф или награда", "Вы совершили правонарушение; избегайте сканирования полицией. При нулевой дурной славе штрафы оплачиваются у Interstellar Factor."),
        "first-canopy-breach" => ("Фонарь кабины пробит", "Система жизнеобеспечения перешла на аварийный кислород. Синтезируйте запас O2 в правой панели и летите к ближайшей станции."),
        "first-srv-deploy" => ("Первый выезд ТРП", "Для возврата на борт включите ручной тормоз под грузовым люком. При опасности на поверхности отпустите корабль на орбиту."),
        _ => ("Мало топлива", "Основной бак опустился ниже 20%. Немедленно летите к звезде KGBFOAM или станции — либо вызовите Fuel Rats.")
    };

    private static (string, string) GetTipPt(string id) => id switch
    {
        "first-undock" => ("Primeira Decolagem", "Recolha o trem de pouso ao sair da plataforma e fique abaixo de 100 m/s na comporta. Triângulos vazados no radar são outros comandantes."),
        "first-fsd-jump" => ("Primeiro Salto Hiperespacial", "Zere o acelerador na contagem regressiva para não colidir com a estrela ao chegar. Verifique se a estrela é KGBFOAM para reabastecer."),
        "first-fuel-scoop" => ("Coleta Solar de Combustível", "Orbite a estrela na zona segura mantendo o calor abaixo de 65%. Afaste-se antes de carregar o FSD."),
        "first-overheat" => ("Superaquecimento Térmico", "A temperatura passou de 100% e os módulos estão sofrendo dano térmico. Lance um dissipador ou afaste-se da estrela imediatamente."),
        "first-interdiction" => ("Alerta de Interdição", "Aponte para o vetor azul de fuga ou zere a aceleração para reduzir a recarga do FSD. Ao sair, coloque 4 pips em SYS e salte para outra estrela."),
        "first-high-g" => ("Aproximação de Alta Gravidade", "A gravidade excede 1,5 G e os propulsores freiam mais devagar. Mantenha o nariz nivelado e evite usar boost apontado para o chão."),
        "first-shields-down" => ("Escudos Desativados", "Seus escudos caíram e o casco sofre dano direto. Coloque 4 pips em ENG e salte para outro sistema."),
        "first-hull-damage" => ("Dano no Casco", "Seu casco está sofrendo impactos diretos sem proteção. Monitore os propulsores e a carlinga e siga para uma estação de reparo."),
        "first-fss-scan" => ("Scanner de Espectro Completo", "Ative o scanner de descoberta, zere o acelerador em supercruzeiro e sintonize mundos valiosos no FSS."),
        "first-dss-map" => ("Mapeamento de Superfície Concluído", "Atingir a meta de sondas rende bônus em mundos terraformáveis e tipo Terra. Áreas azuis indicam locais para exobiologia."),
        "first-docking-granted" => ("Plataforma Designada", "Use a bússola e o localizador de pistas alinhando pelo lado verde da comporta. Lembre-se de baixar o trem de pouso antes de pousar."),
        "first-docked" => ("Atracado com Segurança", "Reabasteça, reponha drones e venda seus dados antes de correr riscos. 'Repair All' não repara a integridade estrutural em Manutenção Avançada."),
        "first-crime" => ("Multa ou Recompensa", "Você cometeu uma infração nesta jurisdição; evite varreduras policiais. Com Notoriedade 0, pague multas com segurança em um Interstellar Factor."),
        "first-canopy-breach" => ("Carlinga Rompida", "O suporte de vida está usando oxigênio de reserva. Sintetize recargas de O2 no painel direito e siga direto para a estação mais próxima."),
        "first-srv-deploy" => ("Primeiro Uso do SRV", "Acione o freio de mão sob a escotilha de carga para embarcar. Dispense a nave para a órbita se houver ameaça em solo."),
        _ => ("Reserva de Combustível", "Seu tanque principal caiu abaixo de 20%. Busque já uma estrela KGBFOAM ou estação — ou acione os Fuel Rats antes de secar.")
    };

    private void ApplyLoadedStateLocked(CadetStateRecord loaded)
    {
        _completed.Clear();
        if (loaded.CompletedIds is not null)
        {
            foreach (var id in loaded.CompletedIds)
            {
                if (!string.IsNullOrWhiteSpace(id) && ValidMilestoneIds.Contains(id.Trim()))
                    _completed.Add(id.Trim());
            }
        }
        _recentTips.Clear();
        if (loaded.RecentTips is not null)
        {
            foreach (var tip in loaded.RecentTips)
            {
                if (tip is not null &&
                    !string.IsNullOrWhiteSpace(tip.MilestoneId) &&
                    ValidMilestoneIds.Contains(tip.MilestoneId.Trim()))
                {
                    _recentTips.Add(tip);
                    if (_recentTips.Count >= 20)
                        break;
                }
            }
        }
    }

    private void LoadFromDisk()
    {
        lock (_ioLock)
        {
            string path;
            lock (_syncLock) path = _storagePath;
            var loaded = ReadFromDiskUnsafe(path);
            if (loaded is null) return;
            lock (_syncLock)
                ApplyLoadedStateLocked(loaded);
        }
    }

    private void InvokeChangedSafe()
    {
        var handler = Changed;
        if (handler is null)
            return;
        foreach (var sub in Delegate.EnumerateInvocationList(handler))
        {
            try { sub(); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("CadetTutor", $"Changed subscriber failed: {ex.Message}"); }
        }
    }

    private void InvokeTipTriggeredSafe(CadetMilestoneTip tip)
    {
        var handler = TipTriggered;
        if (handler is null)
            return;
        foreach (var sub in Delegate.EnumerateInvocationList(handler))
        {
            try { sub(tip); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("CadetTutor", $"TipTriggered subscriber failed: {ex.Message}"); }
        }
    }

    private static CadetStateRecord? ReadFromDiskUnsafe(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var fi = new FileInfo(path);
            if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
            {
                AppDiagnosticsLogger.Warn("CadetTutor", $"Refusing to read reparse-point state file '{path}'.");
                return null;
            }
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) && (new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0)
            {
                AppDiagnosticsLogger.Warn("CadetTutor", $"Refusing to read state file from reparse-point directory '{dir}'.");
                return null;
            }
            const long maxStateFileBytes = 2L * 1024 * 1024;
            if (fi.Length > maxStateFileBytes)
            {
                AppDiagnosticsLogger.Warn("CadetTutor", $"State file '{path}' exceeded 2 MiB safety limit; skipping load.");
                return null;
            }
            return JsonSerializer.Deserialize<CadetStateRecord>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("CadetTutor", $"Failed reading '{path}': {ex.Message}");
            return null;
        }
    }

    private static void WriteToDiskUnsafe(string path, string json)
    {
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir) && (new DirectoryInfo(dir).Attributes & FileAttributes.ReparsePoint) != 0)
            {
                AppDiagnosticsLogger.Warn("CadetTutor", $"Refusing to write state file into reparse-point directory '{dir}'.");
                return;
            }
            if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            {
                AppDiagnosticsLogger.Warn("CadetTutor", $"Refusing to overwrite reparse-point state file '{path}'.");
                return;
            }
            JournalEventHelpers.AtomicWriteUtf8File(path, json);
        }
        catch (Exception ex) { AppDiagnosticsLogger.Warn("CadetTutor", $"Failed saving '{path}': {ex.Message}"); }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
    }
}
