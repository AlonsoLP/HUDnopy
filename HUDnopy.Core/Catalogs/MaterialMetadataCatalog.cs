// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Catalogs/MaterialMetadataCatalog.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Static catalog of Elite Dangerous material categories, grades, and caps.
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;

namespace HUDnopy.Models;

/// <summary>
/// Static catalog of Elite Dangerous material categories, grades, and caps.
/// </summary>
public static class MaterialMetadataCatalog
{
    // Grade values follow EDCD/EDDI's Journal material definitions (MIT):
    // https://github.com/EDCD/EDDI/blob/develop/DataDefinitions/Material.cs
    private static readonly FrozenDictionary<string, int> RawGrades = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["carbon"] = 1, ["iron"] = 1, ["lead"] = 1, ["nickel"] = 1,
        ["phosphorus"] = 1, ["rhenium"] = 1, ["sulphur"] = 1,
        ["arsenic"] = 2, ["chromium"] = 2, ["germanium"] = 2, ["manganese"] = 2,
        ["vanadium"] = 2, ["zinc"] = 2, ["zirconium"] = 2,
        ["boron"] = 3, ["cadmium"] = 3, ["mercury"] = 3, ["molybdenum"] = 3,
        ["niobium"] = 3, ["tin"] = 3, ["tungsten"] = 3,
        ["ruthenium"] = 4, ["selenium"] = 4, ["technetium"] = 4,
        ["tellurium"] = 4, ["yttrium"] = 4, ["antimony"] = 4, ["polonium"] = 4
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, int> EncodedGrades = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["bulkscandata"] = 1, ["disruptedwakeechoes"] = 1,
        ["shieldcyclerecordings"] = 1, ["scrambledemissiondata"] = 1,
        ["legacyfirmware"] = 1, ["encryptedfiles"] = 1,
        ["fsdtelemetry"] = 2, ["shieldsoakanalysis"] = 2,
        ["archivedemissiondata"] = 2, ["consumerfirmware"] = 2,
        ["encryptioncodes"] = 2, ["scanarchives"] = 2,
        ["tg_structuraldata"] = 2,
        ["scandatabanks"] = 3, ["industrialfirmware"] = 3,
        ["symmetrickeys"] = 3, ["wakesolutions"] = 3,
        ["emissiondata"] = 3, ["shielddensityreports"] = 3,
        ["tg_compositiondata"] = 3, ["tg_shutdowndata"] = 3, ["unknownshipsignature"] = 3,
        ["shieldpatternanalysis"] = 4, ["encryptionarchives"] = 4,
        ["decodedemissiondata"] = 4, ["encodedscandata"] = 4,
        ["hyperspacetrajectories"] = 4, ["securityfirmware"] = 4,
        ["ancienthistoricaldata"] = 4, ["ancientculturaldata"] = 4,
        ["ancientbiologicaldata"] = 4, ["ancientlanguagedata"] = 4,
        ["ancienttechnologicaldata"] = 4, ["tg_shipflightdata"] = 4,
        ["tg_shipsystemsdata"] = 4, ["tg_residuedata"] = 4,
        ["unknownwakedata"] = 4, ["guardian_weaponblueprint"] = 4,
        ["guardian_moduleblueprint"] = 4,
        ["compactemissionsdata"] = 5, ["adaptiveencryptors"] = 5,
        ["classifiedscandata"] = 5, ["dataminedwake"] = 5,
        ["embeddedfirmware"] = 5, ["shieldfrequencydata"] = 5,
        ["guardian_vesselblueprint"] = 5
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, int> ManufacturedGrades = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["basicconductors"] = 1, ["chemicalstorageunits"] = 1,
        ["compactcomposites"] = 1, ["crystalshards"] = 1,
        ["gridresistors"] = 1, ["heatconductionwiring"] = 1,
        ["mechanicalscrap"] = 1, ["salvagedalloys"] = 1,
        ["temperedalloys"] = 1, ["wornshieldemitters"] = 1,
        ["guardian_powercell"] = 1, ["guardian_sentinel_wreckagecomponents"] = 1,
        ["chemicalprocessors"] = 2, ["conductivecomponents"] = 2,
        ["filamentcomposites"] = 2, ["uncutfocuscrystals"] = 2,
        ["galvanisingalloys"] = 2, ["heatdispersionplate"] = 2,
        ["heatresistantceramics"] = 2, ["hybridcapacitors"] = 2,
        ["mechanicalequipment"] = 2, ["shieldemitters"] = 2,
        ["tg_causticshard"] = 2, ["guardian_powerconduit"] = 2,
        ["unknowncorechip"] = 2, ["unknowncarapace"] = 2,
        ["chemicaldistillery"] = 3, ["conductiveceramics"] = 3,
        ["electrochemicalarrays"] = 3, ["focuscrystals"] = 3,
        ["heatexchangers"] = 3, ["highdensitycomposites"] = 3,
        ["mechanicalcomponents"] = 3, ["phasealloys"] = 3,
        ["precipitatedalloys"] = 3, ["shieldingsensors"] = 3,
        ["tg_causticgeneratorparts"] = 3,
        ["guardian_sentinel_weaponparts"] = 3, ["guardian_techcomponent"] = 3,
        ["tg_biomechanicalconduits"] = 3,
        ["unknownenergycell"] = 3, ["tg_wreckagecomponents"] = 3,
        ["chemicalmanipulators"] = 4, ["compoundshielding"] = 4,
        ["conductivepolymers"] = 4, ["configurablecomponents"] = 4,
        ["heatvanes"] = 4, ["polymercapacitors"] = 4,
        ["fedproprietarycomposites"] = 4, ["protolightalloys"] = 4,
        ["refinedfocuscrystals"] = 4, ["thermicalloys"] = 4,
        ["tg_causticcrystal"] = 4, ["unknowntechnologycomponents"] = 4,
        ["tg_weaponparts"] = 4,
        ["biotechconductors"] = 5, ["fedcorecomposites"] = 5,
        ["exquisitefocuscrystals"] = 5, ["imperialshielding"] = 5,
        ["improvisedcomponents"] = 5, ["militarygradealloys"] = 5,
        ["militarysupercapacitors"] = 5, ["pharmaceuticalisolators"] = 5,
        ["protoheatradiators"] = 5, ["protoradiolicalloys"] = 5,
        ["tg_propulsionelement"] = 5, ["unknownenergysource"] = 5,
        ["unknownorganiccircuitry"] = 5
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    public static bool TryGetGrade(string category, string name, out int grade)
    {
        grade = 0;
        if (string.IsNullOrEmpty(name))
            return false;

        FrozenDictionary<string, int>? dict = null;
        if (string.Equals(category, "raw", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(category, "elements", StringComparison.OrdinalIgnoreCase))
        {
            dict = RawGrades;
        }
        else if (string.Equals(category, "encoded", StringComparison.OrdinalIgnoreCase))
        {
            dict = EncodedGrades;
        }
        else if (string.Equals(category, "manufactured", StringComparison.OrdinalIgnoreCase))
        {
            dict = ManufacturedGrades;
        }
        return dict is not null && dict.TryGetValue(name, out grade);
    }

    public static int GetMaxCapacity(int? grade) => grade switch
    {
        1 => 300,
        2 => 250,
        3 => 200,
        4 => 150,
        5 => 100,
        _ => 100
    };
}
