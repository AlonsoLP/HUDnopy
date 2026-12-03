// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Services/BindingsService.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Parser for Elite Dangerous .binds XML control profiles and action catalogs.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using HUDnopy.Models;

namespace HUDnopy.Services;

/// <summary>
/// Parser for Elite Dangerous .binds XML control profiles and action catalogs.
/// </summary>
public class BindingsService
{
    private readonly ConfigService _configService;
    private readonly object _reloadLock = new();
    public List<GameBinding> Bindings { get; private set; } = new();
    public string ActiveBindsFilePath { get; private set; } = "No detectado";
    public string ActivePresetName { get; private set; } = "Estándar (Por defecto)";
    public bool UsingDefaultBindings { get; private set; }

    public event Action<List<GameBinding>>? BindingsUpdated;

    private record KnownAction(string ActionId, string DisplayName, string Category, string IconGlyph, string DefaultKey, string? DefaultMod = null);

    [Flags]
    private enum BindsSlotScope
    {
        None = 0,
        General = 1,
        Ship = 2,
        Srv = 4,
        OnFoot = 8,
        All = General | Ship | Srv | OnFoot
    }

    private static readonly List<KnownAction> KnownActions = new()
    {
        // Flight and Navigation
        new("Supercruise", "Supercrucero", "Vuelo y Navegación", "🚀", "Key_J"),
        new("HyperSuperCombination", "Salto Hiperespacial / FSD", "Vuelo y Navegación", "✦", "Key_J", "Key_LeftShift"),
        new("TargetNextRouteSystem", "Siguiente Sistema en Ruta", "Vuelo y Navegación", "🧭", "Key_N"),
        new("ToggleFlightAssist", "Asistencia de Vuelo (FA Off/On)", "Vuelo y Navegación", "🔄", "Key_Z"),
        new("UseBoostJuice", "Impulsores (Boost)", "Vuelo y Navegación", "⚡", "Key_Tab"),
        new("SetSpeedZero", "Velocidad 0% (Parada)", "Vuelo y Navegación", "⏹", "Key_X"),
        new("SetSpeed50", "Velocidad 50% (Zona Azul)", "Vuelo y Navegación", "▶", "Key_Numpad_5"),
        new("SetSpeed75", "Velocidad 75% (Aproximación)", "Vuelo y Navegación", "⏩", "Key_Numpad_7"),
        new("SetSpeed100", "Velocidad 100% (Máxima)", "Vuelo y Navegación", "⏫", "Key_Numpad_8"),
        new("OrbitLinesToggle", "Líneas Orbitales", "Vuelo y Navegación", "🌐", "Key_Equals"),

        // Sistemas de Nave
        new("LandingGearToggle", "Tren de Aterrizaje", "Sistemas de Nave", "🛬", "Key_L"),
        new("ToggleCargoScoop", "Colector de Carga (Cargo Scoop)", "Sistemas de Nave", "📦", "Key_Home"),
        new("ShipSpotLightToggle", "Luces de la Nave", "Sistemas de Nave", "💡", "Key_Insert"),
        new("NightVisionToggle", "Visión Nocturna", "Sistemas de Nave", "👁", "Key_Insert", "Key_LeftAlt"),
        new("PlayerHUDModeToggle", "Modo HUD (Combate / Análisis)", "Sistemas de Nave", "🎛", "Key_M"),
        new("ToggleButtonUpInput", "Navegación Silenciosa (Silent Running)", "Sistemas de Nave", "🔇", "Key_Delete"),

        // Combate y Defensas
        new("DeployHardpointToggle", "Desplegar / Plegar Anclajes", "Combate y Defensas", "⚔", "Key_U"),
        new("DeployHeatSink", "Eyector Térmico (Heatsink)", "Combate y Defensas", "❄", "Key_V"),
        new("UseShieldCell", "Célula de Escudo (SCB)", "Combate y Defensas", "🛡", "Key_C"),
        new("FireChaffLauncher", "Lanzador de Señuelos (Chaff)", "Combate y Defensas", "✨", "Key_B"),
        new("SelectTargetsThreat", "Seleccionar Mayor Amenaza", "Combate y Defensas", "🎯", "Key_H"),
        new("CycleNextTarget", "Siguiente Objetivo", "Combate y Defensas", "⏭", "Key_G"),
        new("CycleFireGroupNext", "Siguiente Grupo de Acción", "Combate y Defensas", "🔫", "Key_N"),

        // Power (Pips)
        new("IncreaseSystemsPower", "Energía a Sistemas (SYS +)", "Energía (Pips)", "🛡", "Key_LeftArrow"),
        new("IncreaseEnginesPower", "Energía a Motores (ENG +)", "Energía (Pips)", "🚀", "Key_UpArrow"),
        new("IncreaseWeaponsPower", "Energía a Armas (WEP +)", "Energía (Pips)", "⚔", "Key_RightArrow"),
        new("ResetPowerDistribution", "Equilibrar Energía (RST)", "Energía (Pips)", "⚖", "Key_DownArrow"),

        // Paneles e Interfaz
        new("GalaxyMapOpen", "Mapa de la Galaxia", "Paneles e Interfaz", "🌌", "Key_1", "Key_LeftShift"),
        new("SystemMapOpen", "Mapa del Sistema", "Paneles e Interfaz", "🪐", "Key_2", "Key_LeftShift"),
        new("ExplorationFSSEnter", "Escáner Espectro Completo (FSS)", "Paneles e Interfaz", "📡", "Key_Apostrophe"),
        new("FocusLeftPanel", "Panel Izquierdo (Navegación)", "Paneles e Interfaz", "◧", "Key_1"),
        new("FocusCommsPanel", "Panel Superior (Comunicaciones)", "Paneles e Interfaz", "💬", "Key_2"),
        new("FocusRadarPanel", "Panel Inferior (Rol / VRE)", "Paneles e Interfaz", "◩", "Key_3"),
        new("FocusRightPanel", "Panel Derecho (Sistemas / Nave)", "Paneles e Interfaz", "◨", "Key_4"),

        // SRV Vehicle
        new("AutoBreakBuggyButton", "Freno de mano SRV", "Vehículo SRV", "🅿", "Key_X"),
        new("HeadlightsBuggyButton", "Luces SRV", "Vehículo SRV", "💡", "Key_Insert"),
        new("ToggleBuggyTurretButton", "Torreta SRV", "Vehículo SRV", "🎯", "Key_U"),
        new("ToggleDriveAssist", "Asistencia de conducción SRV", "Vehículo SRV", "🔄", "Key_Z"),
        new("ToggleCargoScoop_Buggy", "Colector de carga SRV", "Vehículo SRV", "📦", "Key_Home"),
        new("RecallDismissShip", "Llamar / Despedir Nave", "Vehículo SRV", "🚀", ""),

        // A Pie (Odyssey)
        new("HumanoidToggleFlashlightButton", "Linterna del traje", "A Pie (Odyssey)", "🔦", "Key_T"),
        new("HumanoidToggleNightVisionButton", "Visión nocturna traje", "A Pie (Odyssey)", "👁", "Key_N"),
        new("HumanoidToggleShieldsButton", "Escudos del traje", "A Pie (Odyssey)", "🛡", "Key_C"),
        new("HumanoidSwitchWeaponButton", "Cambiar arma", "A Pie (Odyssey)", "🔫", "Key_1"),
        new("HumanoidOpenAccessPanelButton", "Rueda de acceso", "A Pie (Odyssey)", "⚙", "Key_Q"),
        new("HumanoidClearAuthorityLevel", "Limpiar perfil escaneado", "A Pie (Odyssey)", "🧹", ""),

        // DSS y Caza (SLF)
        new("ExplorationSAAExitThirdPerson", "Salir de escáner DSS", "DSS y Caza (SLF)", "📡", "Key_Backspace"),
        new("ExplorationSAAChangeScannedAreaViewToggle", "Alternar vista DSS", "DSS y Caza (SLF)", "🪐", "Key_M"),
        new("OrderAggressiveBehaviour", "Caza: Atacar objetivo", "DSS y Caza (SLF)", "⚔", ""),
        new("OrderDefensiveBehaviour", "Caza: Defender nave", "DSS y Caza (SLF)", "🛡", ""),
        new("OrderHoldPosition", "Caza: Mantener posición", "DSS y Caza (SLF)", "⏹", ""),
        new("OrderRequestDock", "Caza: Solicitar atraque", "DSS y Caza (SLF)", "🛬", ""),

        // Tactical Macros
        new("Macro:CombatPosture", "Macro: Postura de combate", "Macros Tácticas", "⚔", "MACRO"),
        new("Macro:EscapePosture", "Macro: Evasión máxima", "Macros Tácticas", "⚡", "MACRO"),
        new("Macro:ExplorationPosture", "Macro: Modo exploración", "Macros Tácticas", "🔭", "MACRO"),
        new("Macro:SilentEscape", "Macro: Escape silencioso", "Macros Tácticas", "❄", "MACRO")
    };

    public BindingsService(ConfigService configService)
    {
        _configService = configService;
        ReloadBindings();
    }

    public void ReloadBindings()
    {
        List<GameBinding> published;
        lock (_reloadLock)
        {
            var list = KnownActions.Select(ka => new GameBinding
            {
                ActionId = ka.ActionId,
                DisplayName = ka.DisplayName,
                Category = ka.Category,
                IconGlyph = ka.IconGlyph,
                PrimaryDevice = ka.ActionId.StartsWith("Macro:", StringComparison.OrdinalIgnoreCase) ? "Macro" : "Keyboard",
                PrimaryKey = ka.DefaultKey,
                PrimaryModifiers = ka.DefaultMod != null ? new List<string> { ka.DefaultMod } : new List<string>()
            }).ToList();

            var bindsFiles = ResolveActiveBindsFiles();
            var parsedActions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var parsedPresets = new List<string>();
            string? firstParsedFile = null;

            foreach (var (bindsFile, scope) in bindsFiles)
            {
                if (!File.Exists(bindsFile))
                    continue;

                if (ParseBindsXml(bindsFile, scope, list, parsedActions, out string presetName))
                {
                    firstParsedFile ??= bindsFile;
                    if (!string.IsNullOrWhiteSpace(presetName) &&
                        !parsedPresets.Contains(presetName, StringComparer.OrdinalIgnoreCase))
                    {
                        parsedPresets.Add(presetName);
                    }
                }
            }

            if (firstParsedFile != null)
            {
                // Clear hardcoded keyboard defaults for non-macro known actions omitted from the player's .binds files.
                foreach (var binding in list)
                {
                    if (binding.ActionId.StartsWith("Macro:", StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (!parsedActions.Contains(binding.ActionId))
                    {
                        binding.PrimaryDevice = "";
                        binding.PrimaryKey = "";
                        binding.PrimaryModifiers = new List<string>();
                    }
                }

                UsingDefaultBindings = false;
                ActiveBindsFilePath = firstParsedFile;
                ActivePresetName = parsedPresets.Count > 0
                    ? string.Join(" / ", parsedPresets)
                    : Path.GetFileNameWithoutExtension(firstParsedFile);
            }
            else
            {
                UsingDefaultBindings = true;
                ActiveBindsFilePath = "Usando perfil estándar (sin archivo .binds detectado)";
                ActivePresetName = "Teclado Estándar ED";
            }

            foreach (var macro in _configService.Current.CustomMacros ?? Enumerable.Empty<DeckMacroDefinition>())
            {
                if (macro is null || string.IsNullOrWhiteSpace(macro.Id) || string.IsNullOrWhiteSpace(macro.Name))
                    continue;
                string id = macro.Id.StartsWith("Macro:", StringComparison.OrdinalIgnoreCase) ? macro.Id : "Macro:" + macro.Id;
                if (list.Any(b => string.Equals(b.ActionId, id, StringComparison.OrdinalIgnoreCase)))
                    continue;
                list.Add(new GameBinding
                {
                    ActionId = id,
                    DisplayName = macro.Name,
                    Category = "Macros Tácticas",
                    IconGlyph = "⚙",
                    PrimaryDevice = "Macro",
                    PrimaryKey = "MACRO"
                });
            }

            Bindings = list;
            published = list;
        }

        BindingsUpdated?.Invoke(published);
    }

    private List<(string FilePath, BindsSlotScope Scope)> ResolveActiveBindsFiles()
    {
        var result = new List<(string FilePath, BindsSlotScope Scope)>();
        string folder = _configService.Current.BindingsFolderPath;
        string? selected = _configService.Current.SelectedBindsFile;
        if (!string.IsNullOrWhiteSpace(selected) &&
            selected.Trim().EndsWith(".binds", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                string trimmedSelected = selected.Trim();
                bool isFullyQualified = Path.IsPathFullyQualified(trimmedSelected);
                string candidate = isFullyQualified
                    ? Path.GetFullPath(trimmedSelected)
                    : (!string.IsNullOrWhiteSpace(folder) ? Path.GetFullPath(Path.Combine(folder, trimmedSelected)) : "");

                bool pathAllowed = isFullyQualified;
                if (!pathAllowed && !string.IsNullOrWhiteSpace(folder) && !string.IsNullOrEmpty(candidate))
                {
                    string fullFolder = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                    pathAllowed = candidate.StartsWith(fullFolder, StringComparison.OrdinalIgnoreCase);
                }

                if (pathAllowed && !string.IsNullOrEmpty(candidate) && File.Exists(candidate))
                {
                    result.Add((candidate, BindsSlotScope.All));
                    return result;
                }
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Warn("Bindings", $"Invalid selected .binds path '{selected}': {ex.Message}");
            }
        }

        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            return result;

        try
        {
            var allBindsFiles = Directory.GetFiles(folder, "*.binds");
            if (allBindsFiles.Length == 0)
                return result;

            // Try reading StartPreset.4.start (Odyssey multi-line: General/Ship/SRV/OnFoot) or StartPreset.start
            string[] startFiles = { "StartPreset.4.start", "StartPreset.start" };
            foreach (var sf in startFiles)
            {
                string startPath = Path.Combine(folder, sf);
                if (!File.Exists(startPath))
                    continue;

                var lines = ReadLinesShared(startPath);
                if (lines.Count == 0)
                    continue;

                bool isMultiPreset = sf.Equals("StartPreset.4.start", StringComparison.OrdinalIgnoreCase) && lines.Count > 1;
                var aggregatedScopes = new Dictionary<string, BindsSlotScope>(StringComparer.OrdinalIgnoreCase);
                var orderedFiles = new List<string>();

                for (int i = 0; i < lines.Count; i++)
                {
                    string presetName = lines[i];
                    var matching = allBindsFiles
                        .Where(path => IsAnchoredPresetFile(Path.GetFileName(path), presetName))
                        .OrderByDescending(File.GetLastWriteTimeUtc)
                        .FirstOrDefault();

                    if (matching == null)
                        continue;

                    BindsSlotScope slotScope = !isMultiPreset
                        ? BindsSlotScope.All
                        : i switch
                        {
                            0 => BindsSlotScope.General,
                            1 => BindsSlotScope.Ship,
                            2 => BindsSlotScope.Srv,
                            3 => BindsSlotScope.OnFoot,
                            _ => BindsSlotScope.All
                        };

                    if (aggregatedScopes.TryGetValue(matching, out var existingScope))
                    {
                        aggregatedScopes[matching] = existingScope | slotScope;
                    }
                    else
                    {
                        aggregatedScopes[matching] = slotScope;
                        orderedFiles.Add(matching);
                    }
                }

                if (orderedFiles.Count > 0)
                {
                    bool singleFile = orderedFiles.Count == 1;
                    foreach (string filePath in orderedFiles)
                        result.Add((filePath, singleFile ? BindsSlotScope.All : aggregatedScopes[filePath]));
                    return result;
                }
            }

            // If not found via StartPreset, pick the most recently modified .binds file
            string? latest = allBindsFiles
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault();
            if (latest != null)
                result.Add((latest, BindsSlotScope.All));
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Bindings", $"Failed to resolve active .binds file in '{folder}': {ex.Message}");
        }

        return result;
    }

    private static List<string> ReadLinesShared(string path)
    {
        var lines = new List<string>();
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        while (reader.ReadLine() is { } line)
        {
            string trimmed = line.Trim();
            if (!string.IsNullOrEmpty(trimmed))
                lines.Add(trimmed);
        }
        return lines;
    }

    private static bool IsAnchoredPresetFile(string fileName, string presetName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(presetName))
            return false;

        if (fileName.Equals(presetName + ".binds", StringComparison.OrdinalIgnoreCase))
            return true;

        return fileName.StartsWith(presetName + ".", StringComparison.OrdinalIgnoreCase) &&
               fileName.EndsWith(".binds", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ActionMatchesScope(string actionName, BindsSlotScope scope)
    {
        if (scope == BindsSlotScope.All)
            return true;

        BindsSlotScope actionScope;
        if (actionName.StartsWith("Humanoid", StringComparison.OrdinalIgnoreCase))
        {
            actionScope = BindsSlotScope.OnFoot;
        }
        else if (actionName.Contains("Buggy", StringComparison.OrdinalIgnoreCase) ||
                 actionName.Equals("ToggleDriveAssist", StringComparison.OrdinalIgnoreCase) ||
                 actionName.Equals("RecallDismissShip", StringComparison.OrdinalIgnoreCase) ||
                 actionName.Equals("VerticalThrustersButton", StringComparison.OrdinalIgnoreCase) ||
                 actionName.Equals("DriveSpeedAxis", StringComparison.OrdinalIgnoreCase) ||
                 actionName.Equals("SteerAxis", StringComparison.OrdinalIgnoreCase))
        {
            actionScope = BindsSlotScope.Srv;
        }
        else if (actionName.StartsWith("UI_", StringComparison.OrdinalIgnoreCase) ||
                 actionName.StartsWith("Cam", StringComparison.OrdinalIgnoreCase) ||
                 actionName.StartsWith("FreeCam", StringComparison.OrdinalIgnoreCase) ||
                 actionName.StartsWith("PhotoCamera", StringComparison.OrdinalIgnoreCase) ||
                 (actionName.StartsWith("ExplorationFSS", StringComparison.OrdinalIgnoreCase) &&
                  !actionName.Equals("ExplorationFSSEnter", StringComparison.OrdinalIgnoreCase)) ||
                 actionName.StartsWith("ExplorationSAA", StringComparison.OrdinalIgnoreCase) ||
                 actionName.StartsWith("MultiCrew", StringComparison.OrdinalIgnoreCase) ||
                 actionName.StartsWith("GalnetAudio", StringComparison.OrdinalIgnoreCase) ||
                 actionName.StartsWith("HeadLook", StringComparison.OrdinalIgnoreCase) ||
                 actionName.Equals("Pause", StringComparison.OrdinalIgnoreCase) ||
                 actionName.Equals("FriendsMenu", StringComparison.OrdinalIgnoreCase) ||
                 actionName.Equals("MicrophoneMute", StringComparison.OrdinalIgnoreCase) ||
                 actionName.Equals("HMDReset", StringComparison.OrdinalIgnoreCase))
        {
            actionScope = BindsSlotScope.General;
        }
        else
        {
            actionScope = BindsSlotScope.Ship;
        }

        return (scope & actionScope) != 0;
    }

    private static bool ParseBindsXml(
        string filePath,
        BindsSlotScope scope,
        List<GameBinding> targetList,
        HashSet<string> parsedActions,
        out string presetName)
    {
        presetName = "";
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var doc = XDocument.Load(reader);
            var root = doc.Root;
            if (root == null) return false;

            presetName = root.Attribute("PresetName")?.Value ?? Path.GetFileNameWithoutExtension(filePath);
            var dict = targetList.ToDictionary(b => b.ActionId, StringComparer.OrdinalIgnoreCase);

            foreach (var element in root.Elements())
            {
                string actionName = element.Name.LocalName;
                if (!ActionMatchesScope(actionName, scope))
                    continue;
                var primary = element.Element("Primary");
                var secondary = element.Element("Secondary");

                if (primary == null && secondary == null) continue;

                bool alreadyParsed = !parsedActions.Add(actionName);

                string pDev = primary?.Attribute("Device")?.Value ?? "";
                string pKey = primary?.Attribute("Key")?.Value ?? "";
                string sDev = secondary?.Attribute("Device")?.Value ?? "";
                string sKey = secondary?.Attribute("Key")?.Value ?? "";

                bool newHasPrimary = !string.IsNullOrEmpty(pDev) && !string.Equals(pDev, "{NoDevice}", StringComparison.OrdinalIgnoreCase);
                bool newHasSecondary = !string.IsNullOrEmpty(sDev) && !string.Equals(sDev, "{NoDevice}", StringComparison.OrdinalIgnoreCase);

                if (!dict.TryGetValue(actionName, out var binding))
                {
                    // Only add extra actions if they have at least one button or key bound
                    if (!newHasPrimary && !newHasSecondary) continue;

                    binding = new GameBinding
                    {
                        ActionId = actionName,
                        DisplayName = FormatActionId(actionName),
                        Category = "Otros Controles del Juego",
                        IconGlyph = "⚙"
                    };
                    targetList.Add(binding);
                    dict[actionName] = binding;
                }

                bool existingHasPrimary = alreadyParsed &&
                    !string.IsNullOrEmpty(binding.PrimaryDevice) &&
                    !string.Equals(binding.PrimaryDevice, "{NoDevice}", StringComparison.OrdinalIgnoreCase);
                bool existingHasSecondary = alreadyParsed &&
                    !string.IsNullOrEmpty(binding.SecondaryDevice) &&
                    !string.Equals(binding.SecondaryDevice, "{NoDevice}", StringComparison.OrdinalIgnoreCase);

                if (!existingHasPrimary || newHasPrimary)
                {
                    if (primary != null)
                    {
                        binding.PrimaryDevice = pDev;
                        binding.PrimaryKey = pKey;
                        binding.PrimaryModifiers = ParseModifiers(primary);
                    }
                    else if (!alreadyParsed)
                    {
                        binding.PrimaryDevice = "";
                        binding.PrimaryKey = "";
                        binding.PrimaryModifiers = new List<string>();
                    }
                }

                if (!existingHasSecondary || newHasSecondary)
                {
                    if (secondary != null)
                    {
                        binding.SecondaryDevice = sDev;
                        binding.SecondaryKey = sKey;
                        binding.SecondaryModifiers = ParseModifiers(secondary);
                    }
                    else if (!alreadyParsed)
                    {
                        binding.SecondaryDevice = "";
                        binding.SecondaryKey = "";
                        binding.SecondaryModifiers = new List<string>();
                    }
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Warn("Bindings", $"Failed to parse '{Path.GetFileName(filePath)}': {ex.Message}");
            return false;
        }
    }

    private static List<string> ParseModifiers(XElement bindingNode)
    {
        var result = new List<string>();
        foreach (var modifier in bindingNode.Elements("Modifier"))
        {
            string key = modifier.Attribute("Key")?.Value ?? "";
            if (string.IsNullOrEmpty(key))
                continue;

            string device = modifier.Attribute("Device")?.Value ?? "";
            if (!string.IsNullOrEmpty(device) && !string.Equals(device, "Keyboard", StringComparison.OrdinalIgnoreCase))
            {
                // Preserve non-keyboard modifier device prefix so InputSimulatorService never mistakes it for a keyboard key.
                result.Add($"{device}:{key}");
            }
            else
            {
                result.Add(key);
            }
        }
        return result;
    }

    private static string FormatActionId(string actionId)
    {
        var sb = new System.Text.StringBuilder(actionId.Length + 4);
        for (int i = 0; i < actionId.Length; i++)
        {
            if (i > 0 && char.IsUpper(actionId[i]) && !char.IsUpper(actionId[i - 1]))
            {
                sb.Append(' ');
            }
            sb.Append(actionId[i]);
        }
        return sb.ToString();
    }
}

