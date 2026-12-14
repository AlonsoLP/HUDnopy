// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/AiCopilot/CadetTutorService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Opt-in Zero-LLM New Commander coaching service emitting concise
//              two-sentence explanations once per milestone per commander FID.
// -----------------------------------------------------------------------------

using System;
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
    private bool _lowFuelNotifiedThisFlight;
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
        string currentPath;
        lock (_syncLock)
            currentPath = _storagePath;
        if (string.Equals(currentPath, targetPath, StringComparison.OrdinalIgnoreCase))
            return;

        string? jsonToAdopt = null;
        lock (_ioLock)
        {
            var loaded = File.Exists(targetPath) ? ReadFromDisk(targetPath) : null;
            lock (_syncLock)
            {
                _storagePath = targetPath;
                if (loaded is not null)
                {
                    _completed.Clear();
                    foreach (var id in loaded.CompletedIds) _completed.Add(id);
                    _recentTips.Clear();
                    _recentTips.AddRange(loaded.RecentTips.Take(20));
                }
                else if (isInitialAdoption && _completed.Count > 0)
                {
                    jsonToAdopt = JsonSerializer.Serialize(new CadetStateRecord(_completed.ToHashSet(StringComparer.OrdinalIgnoreCase), _recentTips.ToList()), JsonOptions);
                }
                else if (!isInitialAdoption)
                {
                    _completed.Clear();
                    _recentTips.Clear();
                }
            }

            if (jsonToAdopt is not null)
            {
                try { JournalEventHelpers.AtomicWriteUtf8File(targetPath, jsonToAdopt); }
                catch (Exception ex) { AppDiagnosticsLogger.Warn("CadetTutor", $"Failed adopting milestones: {ex.Message}"); }
            }
        }

        Changed?.Invoke();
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
        Changed?.Invoke();
        return GetSnapshot();
    }

    public CadetTutorSnapshot ResetMilestones()
    {
        string path;
        string json;
        lock (_syncLock)
        {
            _completed.Clear();
            _recentTips.Clear();
            _lowFuelNotifiedThisFlight = false;
            path = _storagePath;
            json = JsonSerializer.Serialize(new CadetStateRecord(new HashSet<string>(StringComparer.OrdinalIgnoreCase), new List<CadetMilestoneTip>()), JsonOptions);
        }

        WriteToDisk(path, json);
        Changed?.Invoke();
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

        CadetMilestoneTip? latest = tips.Count > 0 ? tips[0] : null;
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
            RecentTips: tips);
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
            _lowFuelNotifiedThisFlight = false;

        if (state.InMainShip && state.HasFuelTelemetry && state.HasFuelCapacity && state.FuelMax > 0)
        {
            double pct = (state.FuelMain + state.FuelReservoir) / state.FuelMax * 100.0;
            if (pct <= 20.0 && !_lowFuelNotifiedThisFlight)
            {
                _lowFuelNotifiedThisFlight = true;
                TryTriggerMilestone("first-low-fuel", DateTimeOffset.UtcNow);
            }
        }

        if (state.ApproachBodyGravityG is >= 1.5)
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

        string? milestone = ev.EventType switch
        {
            "Undocked" => "first-undock",
            "FSDJump" => "first-fsd-jump",
            "FuelScoop" => "first-fuel-scoop",
            "HeatWarning" => "first-overheat",
            "Interdicted" => "first-interdiction",
            "ShieldState" when ev.Data.TryGetProperty("ShieldsUp", out var su) && su.ValueKind == JsonValueKind.False => "first-shields-down",
            "HullDamage" => "first-hull-damage",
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
            if (ev.Data.TryGetProperty("SurfaceGravity", out var sg) && sg.TryGetDouble(out double gMs2) && (gMs2 / 9.81) >= 1.5)
                TryTriggerMilestone("first-high-g", ev.Timestamp);
            return;
        }

        if (milestone is not null)
            TryTriggerMilestone(milestone, ev.Timestamp);
    }

    private void TryTriggerMilestone(string milestoneId, DateTimeOffset ts)
    {
        string lang;
        lock (ConfigService.StateSyncRoot)
            lang = _configService.Current.InterfaceLanguage;

        var (title, body) = ResolveLocalizedTip(milestoneId, lang);
        var tip = new CadetMilestoneTip(milestoneId, title, body, ts);

        string pathToSave;
        string jsonToSave;
        lock (_syncLock)
        {
            if (!_completed.Add(milestoneId))
                return;
            _recentTips.Insert(0, tip);
            if (_recentTips.Count > 20)
                _recentTips.RemoveRange(20, _recentTips.Count - 20);
            pathToSave = _storagePath;
            jsonToSave = JsonSerializer.Serialize(
                new CadetStateRecord(_completed.ToHashSet(StringComparer.OrdinalIgnoreCase), _recentTips.ToList()),
                JsonOptions);
        }

        WriteToDisk(pathToSave, jsonToSave);
        TipTriggered?.Invoke(tip);
        Changed?.Invoke();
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

    private static (string, string) GetTipFr(string id) => GetTipEn(id) switch
    {
        var (t, e) => id switch
        {
            "first-undock" => ("Premier Décollage", "Rentrez le train après la plateforme et restez sous 100 m/s dans le sas. Les triangles creux sur le radar indiquent d'autres commandants."),
            "first-fsd-jump" => ("Premier Saut Hyperespace", "Mettez les gaz à zéro pendant le décompte pour éviter l'étoile à l'arrivée. Vérifiez si l'étoile est de classe KGBFOAM."),
            _ => (t, e)
        }
    };

    private static (string, string) GetTipDe(string id) => GetTipEn(id) switch
    {
        var (t, e) => id switch
        {
            "first-undock" => ("Erster Abdock-Vorgang", "Fahrwerk einziehen und unter 100 m/s durch die Schleuse fliegen. Hohle Dreiecke auf dem Radar sind echte Kommandanten."),
            "first-fsd-jump" => ("Erster Hyperraumsprung", "Schub beim Countdown auf null setzen, um nicht in den Stern zu fliegen. KGBFOAM-Sterne erlauben Treibstoffaufnahme."),
            _ => (t, e)
        }
    };

    private static (string, string) GetTipRu(string id) => GetTipEn(id) switch
    {
        var (t, e) => id switch
        {
            "first-undock" => ("Первый взлёт", "Уберите шасси после площадки и держите скорость ниже 100 м/с в шлюзе. Пустые треугольники на радаре — другие командиры."),
            "first-fsd-jump" => ("Первый гиперпрыжок", "Сбросьте тягу на ноль во время отсчёта, чтобы не врезаться в звезду. Звёзды класса KGBFOAM подходят для заправки."),
            _ => (t, e)
        }
    };

    private static (string, string) GetTipPt(string id) => GetTipEn(id) switch
    {
        var (t, e) => id switch
        {
            "first-undock" => ("Primeira Decolagem", "Recolha o trem de pouso ao sair da plataforma e fique abaixo de 100 m/s na comporta. Triângulos vazados no radar são outros comandantes."),
            "first-fsd-jump" => ("Primeiro Salto Hiperespacial", "Zere o acelerador na contagem regressiva para não colidir com a estrela ao chegar. Verifique se a estrela é KGBFOAM para reabastecer."),
            _ => (t, e)
        }
    };

    private void LoadFromDisk()
    {
        string path;
        lock (_syncLock) path = _storagePath;
        var loaded = ReadFromDisk(path);
        if (loaded is null) return;
        lock (_syncLock)
        {
            _completed.Clear();
            foreach (var id in loaded.CompletedIds) _completed.Add(id);
            _recentTips.Clear();
            _recentTips.AddRange(loaded.RecentTips.Take(20));
        }
    }

    private CadetStateRecord? ReadFromDisk(string path)
    {
        lock (_ioLock)
        {
            try
            {
                if (!File.Exists(path)) return null;
                return JsonSerializer.Deserialize<CadetStateRecord>(File.ReadAllText(path), JsonOptions);
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("CadetTutor", $"Failed reading '{path}': {ex.Message}");
                return null;
            }
        }
    }

    private void WriteToDisk(string path, string json)
    {
        lock (_ioLock)
        {
            try { JournalEventHelpers.AtomicWriteUtf8File(path, json); }
            catch (Exception ex) { AppDiagnosticsLogger.Warn("CadetTutor", $"Failed saving '{path}': {ex.Message}"); }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _fileWatcher.StateUpdated -= OnShipStateUpdated;
        _gameEvents.JournalEventReceived -= OnJournalEventReceived;
    }
}
