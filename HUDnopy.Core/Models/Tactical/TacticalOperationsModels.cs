// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        HUDnopy.Core/Models/Tactical/TacticalOperationsModels.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Models, telemetry snapshots, persistence DTOs, and canonical offline
//              Rare Goods catalog for Category 16 (Anti-Xeno tactical assistant,
//              smuggling & illicit cargo protocol, and ~160 Ly rare route planner).
// -----------------------------------------------------------------------------

using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace HUDnopy.Models;

/// <summary>
/// Aggregated session kill breakdown for a single Thargoid variant.
/// </summary>
public sealed record AntiXenoKillSummary(
    string Variant,
    int Kills,
    long Credits,
    string CreditsDisplay);

/// <summary>
/// Immutable telemetry snapshot for the Anti-Xeno (AX) tactical assistant.
/// </summary>
public sealed record AntiXenoTacticalSnapshot(
    bool InThargoidEncounter,
    bool CausticActive,
    bool ShutdownFieldWarning,
    string ActiveAlertCue,
    int TotalKills,
    long TotalAxBonds,
    double KillsPerHour,
    int Scouts,
    int Hunters,
    int Cyclops,
    int Basilisk,
    int Medusa,
    int Hydra,
    int Orthrus,
    string SummaryText,
    IReadOnlyList<AntiXenoKillSummary> Breakdown)
{
    /// <summary>Empty default snapshot before any AX encounter or kill occurs.</summary>
    public static AntiXenoTacticalSnapshot Empty { get; } = new(
        InThargoidEncounter: false,
        CausticActive: false,
        ShutdownFieldWarning: false,
        ActiveAlertCue: "",
        TotalKills: 0,
        TotalAxBonds: 0,
        KillsPerHour: 0,
        Scouts: 0,
        Hunters: 0,
        Cyclops: 0,
        Basilisk: 0,
        Medusa: 0,
        Hydra: 0,
        Orthrus: 0,
        SummaryText: "AX Standing By · 0 kills · 0 Cr",
        Breakdown: Array.Empty<AntiXenoKillSummary>());
}

/// <summary>
/// Immutable telemetry snapshot for preventive smuggling &amp; illicit cargo protocol.
/// </summary>
public sealed record SmugglingProtocolSnapshot(
    bool HasIllicitCargo,
    bool HasWantedPassengers,
    int StolenTons,
    int WantedPassengerCount,
    int HeatsinkAmmoRemaining,
    string DestinationSystem,
    string DestinationSecurity,
    string RiskLevel,
    string ProtocolAdvice,
    string SummaryText)
{
    /// <summary>Empty default snapshot when cargo hold and cabins are clear.</summary>
    public static SmugglingProtocolSnapshot Empty { get; } = new(
        HasIllicitCargo: false,
        HasWantedPassengers: false,
        StolenTons: 0,
        WantedPassengerCount: 0,
        HeatsinkAmmoRemaining: 0,
        DestinationSystem: "",
        DestinationSecurity: "",
        RiskLevel: "CLEAR",
        ProtocolAdvice: "Hold and passenger cabins are clean.",
        SummaryText: "CLEAR · 0t stolen · 0 wanted pax · 0 heatsink ammo");
}

/// <summary>
/// Single tracked rare commodity lot with purchase origin coordinates and distance progress toward ~160 Ly.
/// </summary>
public sealed record RareGoodLotItem(
    string CommodityKey,
    string CommodityName,
    int Quantity,
    long UnitBuyPrice,
    string OriginSystem,
    double OriginX,
    double OriginY,
    double OriginZ,
    double CurrentDistanceLy,
    double OptimalPercent,
    bool IsOptimalReady,
    string DistanceDisplay,
    string StatusBadge);

/// <summary>
/// Immutable snapshot of all carried Rare Goods and their live distance progress from purchase origin.
/// </summary>
public sealed record RareGoodsSnapshot(
    int ActiveLots,
    int TotalTons,
    int OptimalReadyCount,
    double MaxDistanceLy,
    double OptimalTargetLy,
    string SummaryText,
    IReadOnlyList<RareGoodLotItem> Lots)
{
    /// <summary>Empty default snapshot when no rare goods are currently tracked.</summary>
    public static RareGoodsSnapshot Empty { get; } = new(
        ActiveLots: 0,
        TotalTons: 0,
        OptimalReadyCount: 0,
        MaxDistanceLy: 0,
        OptimalTargetLy: 160,
        SummaryText: "No active rare good lots tracked (target ~160 Ly).",
        Lots: Array.Empty<RareGoodLotItem>());
}

/// <summary>
/// Mutable persistence entry stored in rare-goods.json so tracked rare purchases survive restarts.
/// </summary>
public sealed class RareGoodPersistedLot
{
    public string CommodityKey { get; set; } = "";
    public string CommodityName { get; set; } = "";
    public int Quantity { get; set; }
    public long UnitBuyPrice { get; set; }
    public string OriginSystem { get; set; } = "";
    public double OriginX { get; set; }
    public double OriginY { get; set; }
    public double OriginZ { get; set; }
    public bool HasOriginCoords { get; set; } = true;
    public bool AlertFired { get; set; }
}

/// <summary>
/// Root persistence DTO serialized to rare-goods.json via CoreJsonContext.
/// </summary>
public sealed class RareGoodsPersistenceDto
{
    public List<RareGoodPersistedLot> Lots { get; set; } = new();
}

/// <summary>
/// Offline canonical lookup catalog of Elite Dangerous rare commodities mapped from journal internal names.
/// </summary>
public static class RareGoodsCatalog
{
    /// <summary>Canonical optimal profit plateau distance in light years (~160 Ly).</summary>
    public const double DefaultOptimalSellDistanceLy = 160.0;

    private static readonly FrozenDictionary<string, string> Catalog = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["aganipprush"] = "Aganippe Rush",
        ["aganipperush"] = "Aganippe Rush",
        ["aepyornisegg"] = "Aepyornis Egg",
        ["alacarakmoskinart"] = "Alacarakmo Skin Art",
        ["albinoquechuamammothmeat"] = "Albino Quechua Mammoth Meat",
        ["altairianskin"] = "Altairian Skin",
        ["alyabodilysoap"] = "Alya Body Soap",
        ["anduligafireworks"] = "Anduliga Fire Works",
        ["anynacoffee"] = "Any Na Coffee",
        ["apaovietii"] = "Apa Vietii",
        ["arieanmilk"] = "Ariean Milk",
        ["aroucaconventualsweets"] = "Arouca Conventual Sweets",
        ["aussiebushmeat"] = "HIP 10175 Bush Meat",
        ["azcangeliweed"] = "Az Cancri Formula 42",
        ["azuremilk"] = "Azure Milk",
        ["buckyballbeermat"] = "Buckyball Beer Mats",
        ["balthasinevacuumkrill"] = "Baltha'sine Vacuum Krill",
        ["baltahsinevacuumkrill"] = "Baltah'sine Vacuum Krill",
        ["bankiamphibiousleather"] = "Banki Amphibious Leather",
        ["bastiansnakegin"] = "Bast Snake Gin",
        ["bastsnakegin"] = "Bast Snake Gin",
        ["belalansrayleather"] = "Belalans Ray Leather",
        ["borasetanipathogenetics"] = "Borasetani Pathogenetics",
        ["cd75kittenbrandcoffee"] = "CD-75 Kitten Brand Coffee",
        ["centaurimegagin"] = "Centauri Mega Gin",
        ["ceremonialheiketea"] = "Ceremonial Heike Tea",
        ["heiketea"] = "Ceremonial Heike Tea",
        ["cetirabbits"] = "Ceti Rabbits",
        ["chameleoncloth"] = "Chameleon Cloth",
        ["chateaudeaegaeon"] = "Chateau De Aegaeon",
        ["cherbonessbloodcrystals"] = "Cherbones Blood Crystals",
        ["cherbonesbloodcrystals"] = "Cherbones Blood Crystals",
        ["chieuink"] = "Chi Eridani Marine Paste",
        ["chieridanimarinepaste"] = "Chi Eridani Marine Paste",
        ["coquimspongiformvictuals"] = "Coquim Spongiform Victuals",
        ["cromsilverfesh"] = "Crom Silver Fesh",
        ["damnacapillaries"] = "Damna Carapaces",
        ["damnacarapaces"] = "Damna Carapaces",
        ["deltaphoenicispalms"] = "Delta Phoenicis Palms",
        ["deuringastruffles"] = "Deuringas Truffles",
        ["disomaicorn"] = "Diso Ma Corn",
        ["disomacorn"] = "Diso Ma Corn",
        ["eleuthermanthermals"] = "Eleu Thermals",
        ["eleuthermals"] = "Eleu Thermals",
        ["epsilonindibourbon"] = "Epsilon Indi Bourbon",
        ["eraninpearlwhisky"] = "Eranin Pearl Whisky",
        ["eshuumbrellas"] = "Eshu Umbrellas",
        ["esusekucaviar"] = "Esuseku Caviar",
        ["ethgrezeteabuds"] = "Ethgreze Tea Buds",
        ["fujintea"] = "Fujin Tea",
        ["galindosnecks"] = "Galactic Travel Guide",
        ["geawendancedust"] = "Geawen Dance Dust",
        ["gerasiangueuzebeer"] = "Gerasian Gueuze Beer",
        ["giantirukamasnails"] = "Giant Irukama Snails",
        ["giantverrix"] = "Giant Verrix",
        ["gilyasignatureweapons"] = "Gilya Signature Weapons",
        ["gomanyauponcoffee"] = "Goman Yaupon Coffee",
        ["haidneblackbrew"] = "Haiden Black Brew",
        ["haidenblackbrew"] = "Haiden Black Brew",
        ["harasweet"] = "Harma Silver Sea Rum",
        ["havasupaidreamcatcher"] = "Havasupai Dream Catcher",
        ["helvetitjpearls"] = "Helvetitj Pearls",
        ["hip10175bushmeat"] = "HIP 10175 Bush Meat",
        ["hip118311swarm"] = "HIP 118311 Swarm",
        ["hip41181squid"] = "HIP Proto-Squid",
        ["hip80364organophosphate"] = "HIP 80364 Organophosphate",
        ["hiporganophosphates"] = "HIP 59533 Organophosphates",
        ["holvaduelingswords"] = "Holva Duelling Blades",
        ["holvaduellingblades"] = "Holva Duelling Blades",
        ["hr7221wheat"] = "HR 7221 Wheat",
        ["huttonmugs"] = "The Hutton Mug",
        ["thehuttonmug"] = "The Hutton Mug",
        ["indibourbon"] = "Indi Bourbon",
        ["jaquesquinentianstill"] = "Jaques Quinentian Still",
        ["jaradharrepuzzlebox"] = "Jaradharre Puzzle Box",
        ["jarouarice"] = "Jaroua Rice",
        ["jotunmookah"] = "Jotun Mookah",
        ["kachiriginleeches"] = "Kachirigin Filter Leeches",
        ["kachiriginfilterleeches"] = "Kachirigin Filter Leeches",
        ["kamitracigars"] = "Kamitra Cigars",
        ["kamorinhistoricweapons"] = "Kamorin Historic Weapons",
        ["kareticouture"] = "Karetii Couture",
        ["karetiicouture"] = "Karetii Couture",
        ["karsukilocusts"] = "Karsuki Locusts",
        ["kinagoinstruments"] = "Kinago Violins",
        ["kinagoviolins"] = "Kinago Violins",
        ["konggaale"] = "Kongga Ale",
        ["korokungpellets"] = "Koro Kung Pellets",
        ["lavianbrandy"] = "Lavian Brandy",
        ["leatheryeggs"] = "Leathery Eggs",
        ["leestianeviljuice"] = "Leestian Evil Juice",
        ["livehecateseaworms"] = "Live Hecate Sea Worms",
        ["ltthyperweet"] = "LTT Hypersweet",
        ["ltthypersweet"] = "LTT Hypersweet",
        ["lucanonionhead"] = "Lucan Onionhead",
        ["lyraesongberries"] = "Lyrae Weed",
        ["masterchefs"] = "Master Chefs",
        ["mechucoshightea"] = "Mechucos High Tea",
        ["medblupest"] = "Medb Starlube",
        ["medbstarlube"] = "Medb Starlube",
        ["metaalloys"] = "Meta-Alloys",
        ["mokojingbeastfeast"] = "Mokojing Beast Feast",
        ["momusbogspaniel"] = "Momus Bog Spaniel",
        ["motronacaviar"] = "Motrona Experience Jelly",
        ["motronaexperiencejelly"] = "Motrona Experience Jelly",
        ["mukusubiichitinos"] = "Mukusubii Chitin-os",
        ["mulachigiantfungus"] = "Mulachi Giant Fungus",
        ["neritusberries"] = "Neritus Berries",
        ["ngadandarifireopals"] = "Ngadandari Fire Opals",
        ["ngunamodernantiques"] = "Nguna Modern Antiques",
        ["njangarisaddles"] = "Njangari Saddles",
        ["noneuclidianexotanks"] = "Non Euclidian Exotanks",
        ["noneuclideanexotanks"] = "Non Euclidian Exotanks",
        ["ochoengchillies"] = "Ochoeng Chillies",
        ["onionhead"] = "Onionhead",
        ["onionheadalpha"] = "Onionhead Alpha Strain",
        ["onionheadbeta"] = "Onionhead Beta Strain",
        ["onionheadc"] = "Onionhead Gamma Strain",
        ["ophiuchisexinoartefacts"] = "Ophiuch Exino Artefacts",
        ["orrereviciousbrew"] = "Orrerian Vicious Brew",
        ["orrerianviciousbrew"] = "Orrerian Vicious Brew",
        ["pantaaprayersticks"] = "Pantaa Prayer Sticks",
        ["pavoniseargrubs"] = "Pavonis Ear Grubs",
        ["rajukrustoves"] = "Rajukru Multi-Stoves",
        ["rajukrumultistoves"] = "Rajukru Multi-Stoves",
        ["rusanioldsmokey"] = "Rusani Old Smokey",
        ["sanumameat"] = "Sanuma Decorative Meat",
        ["sanumadecorativemeat"] = "Sanuma Decorative Meat",
        ["saxonwine"] = "Saxon Wine",
        ["shanscharisorchid"] = "Shan's Charis Orchid",
        ["soontillrelics"] = "Soontill Relics",
        ["sothiscrystallinegold"] = "Sothis Crystalline Gold",
        ["tanmarktranquiltea"] = "Tanmark Tranquil Tea",
        ["tarachspice"] = "Tarach Spice",
        ["taurichimes"] = "Tauri Chimes",
        ["thrutiscream"] = "Thrutis Cream",
        ["tiegfriessynthsilk"] = "Tiegfries Synth Silk",
        ["tiolcewaste2paste"] = "Tiolce Waste2Paste Units",
        ["tiolcewaste2pasteunits"] = "Tiolce Waste2Paste Units",
        ["toxandjivirocide"] = "Toxandji Virocide",
        ["uszaiantreegrub"] = "Uszaian Tree Grub",
        ["utgaroarmillennialeggs"] = "Utgaroar Millennial Eggs",
        ["uzumokulowgwings"] = "Uzumoku Low-G Wings",
        ["vherculisbodyrub"] = "V Herculis Body Rub",
        ["vegaslimweed"] = "Vega Slimweed",
        ["vidavantianlace"] = "Vidavantian Lace",
        ["volkhabbeedrones"] = "Volkhab Bee Drones",
        ["watersofshintara"] = "The Waters of Shintara",
        ["thewatersofshintara"] = "The Waters of Shintara",
        ["wheemetewheatcakes"] = "Wheemete Wheat Cakes",
        ["witchhaulkobebeef"] = "Witchhaul Kobe Beef",
        ["wolf1301fesh"] = "Wolf Fesh",
        ["wolffesh"] = "Wolf Fesh",
        ["wulpahyperboresystems"] = "Wulpa Hyperbore Systems",
        ["wuthielokufroth"] = "Wuthielo Ku Froth",
        ["xihecompanions"] = "Xihe Biomorphic Companions",
        ["xihebiomorphiccompanions"] = "Xihe Biomorphic Companions",
        ["yasokondileaf"] = "Yaso Kondi Leaf",
        ["zeesszeantglue"] = "Zeessze Ant Grub Glue",
        ["zeesszeantgrubglue"] = "Zeessze Ant Grub Glue",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Normalizes a journal commodity key or localized name into an ASCII alphanumeric lookup key.
    /// </summary>
    public static string NormalizeKey(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return "";

        string trimmed = raw.Trim();
        if (trimmed.StartsWith('$'))
            trimmed = trimmed[1..];
        if (trimmed.EndsWith("_name;", StringComparison.OrdinalIgnoreCase))
            trimmed = trimmed[..^6];
        else if (trimmed.EndsWith(';'))
            trimmed = trimmed[..^1];

        var sb = new StringBuilder(trimmed.Length);
        foreach (char ch in trimmed)
        {
            if (char.IsLetterOrDigit(ch))
                sb.Append(char.ToLowerInvariant(ch));
        }

        return sb.ToString();
    }

    /// <summary>
    /// Resolves a commodity internal name or localized name against the canonical Rare Goods catalog.
    /// </summary>
    public static bool TryGetDisplayName(string? rawType, string? rawLocalised, out string normalizedKey, out string displayName)
    {
        normalizedKey = NormalizeKey(rawType);
        if (!string.IsNullOrEmpty(normalizedKey) && Catalog.TryGetValue(normalizedKey, out string? found))
        {
            displayName = found;
            return true;
        }

        string locKey = NormalizeKey(rawLocalised);
        if (!string.IsNullOrEmpty(locKey) && Catalog.TryGetValue(locKey, out found))
        {
            normalizedKey = locKey;
            displayName = found;
            return true;
        }

        displayName = "";
        return false;
    }

    /// <summary>
    /// Formats credit rewards cleanly with grouped separators.
    /// </summary>
    public static string FormatCredits(long credits) =>
        string.Format(CultureInfo.InvariantCulture, "{0:N0} Cr", credits);
}
