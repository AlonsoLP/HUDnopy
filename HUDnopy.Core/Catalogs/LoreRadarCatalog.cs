// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Catalogs/LoreRadarCatalog.cs
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Curated 3D catalog of Generation Ships, INRA Bases, and historic
//              lore landmarks with Sol-centered galactic coordinates.
// -----------------------------------------------------------------------------

namespace HUDnopy.Services;

/// <summary>
/// Curated lore landmarks (Generation Ships, INRA settlements, and historic beacons) with 3D coordinates.
/// </summary>
public static class LoreRadarCatalog
{
    public sealed record LoreSiteDef(
        string Id,
        string Category,
        string Name,
        string SystemName,
        string BodyOrLocation,
        double X,
        double Y,
        double Z,
        string LoreTeaser);

    public static readonly LoreSiteDef[] Sites =
    [
        // 16 Iconic Generation Ships
        new("gen-lycaon", "Generation Ship", "Lycaon", "Alaunus", "Orbit", -13.19, -22.28, -51.41, "First discovered generation ship audio logs"),
        new("gen-thetis", "Generation Ship", "Thetis", "Nefertem", "Nefertem 6 a", 65.81, -93.19, -58.97, "Uninhabited ship haunted by signal madness"),
        new("gen-venusian", "Generation Ship", "Venusian", "Kitae", "Kitae B 6", -81.16, 48.03, 55.34, "Raiders boarded and met lethal defenses"),
        new("gen-atlas", "Generation Ship", "Atlas", "Charick Drift", "Orbit", 85.44, 5.19, 100.38, "Sacrifice to save generations from radiation"),
        new("gen-hyperion", "Generation Ship", "Hyperion", "Lalande 2966", "Lalande 2966 4", -76.53, 30.81, 31.19, "Plague lockdown and mutiny audio logs"),
        new("gen-pleione", "Generation Ship", "Pleione", "Hez Ur", "Hez Ur 5", -35.84, 93.31, -83.13, "Genetic experiment rebellion aboard ship"),
        new("gen-odysseus", "Generation Ship", "Odysseus", "Ross 859", "Ross 859 B 1", -89.56, 20.13, -38.94, "Rogue AI lockdown inside generational hull"),
        new("gen-demeter", "Generation Ship", "Demeter", "Misisture", "Misisture 2", -66.59, -63.13, 35.81, "Agricultural biome collapse during voyage"),
        new("gen-phobos", "Generation Ship", "Phobos", "Coelaci", "Orbit", -64.44, 83.22, -60.22, "Extreme fear experiment during transit"),
        new("gen-achilles", "Generation Ship", "Achlys", "HIP 114458", "HIP 114458 A 2", -84.78, -117.03, 16.97, "Autopilot brought dead vessel to destination ELW"),
        new("gen-artemis", "Generation Ship", "Artemis", "Mu Cassiopeia", "C 1", 72.41, -74.06, 85.56, "Sabotage and cryopod failure logs"),
        new("gen-spear-of-hope", "Generation Ship", "Spear of Hope", "HIP 21654", "A 1 a", -117.75, -94.00, -104.25, "Last surviving crew message log"),
        new("gen-lazarus", "Generation Ship", "Lazarus", "Virudnir", "Virudnir 6", 69.56, -77.19, 98.72, "Automated hibernation distress beacon"),
        new("gen-epimetheus", "Generation Ship", "Epimetheus", "HR 2351", "Sector", -129.06, -34.25, -49.59, "Sister derelict trajectory logs"),
        new("gen-golconda", "Generation Ship", "Golconda", "Upaniklis", "Upaniklis B 3", 121.03, 18.81, -48.31, "Living generation ship rediscovered in 3305"),
        new("gen-hesperus", "Generation Ship", "Hesperus", "Perseus Dark Region KC-V c2-2", "Orbit", -432.00, -158.00, -834.00, "Azimuth/Salvation dreadnought-era mystery"),

        // 10 Abandoned INRA Bases (Mycoid / 1st Thargoid War)
        new("inra-hollis", "INRA Base", "Hollis Gateway", "Hermitage", "Hermitage 4 a", -44.66, -24.16, 48.59, "First discovered abandoned INRA research outpost"),
        new("inra-klatt", "INRA Base", "Klatt Enterprises", "Alnath", "Alnath A 2 a a", -180.50, -34.09, -63.03, "Mycoid bioweapon agricultural testing logs"),
        new("inra-mayes", "INRA Base", "Mayes Chemical Plant", "HIP 59382", "HIP 59382 1 b", -19.50, -70.66, 97.69, "Chemical synthesis facility for Mycoid"),
        new("inra-stuart", "INRA Base", "Stuart Retreat", "HIP 15329", "HIP 15329 A 3 c", -101.81, -135.47, -141.78, "Captured Thargoid specimen interrogation logs"),
        new("inra-carmichael", "INRA Base", "Carmichael Point", "HIP 16824", "HIP 16824 A 2 f", -96.59, -120.72, -110.97, "Weaponized Mycoid ordinance stockpile"),
        new("inra-stack", "INRA Base", "The Stack", "HIP 12099", "HIP 12099 1 a", -117.16, -83.16, -222.38, "Command nexus tied to CMDR John Jameson"),
        new("inra-hogan", "INRA Base", "Hogan Depot", "HIP 7158", "HIP 7158 A 2 b", -68.97, -109.78, -51.72, "Logistics hub shipping Mycoid prototypes"),
        new("inra-velasquez", "INRA Base", "Velasquez Medical", "LP 389-95", "LP 389-95 7", 45.75, 118.44, 24.47, "Human pathogen inoculation research records"),
        new("inra-taylor", "INRA Base", "Taylor Keep", "12 Trianguli", "12 Trianguli A 1", -47.91, -45.59, -5.06, "Heavy security INRA test range"),
        new("inra-almeida", "INRA Base", "Almeida Landing", "Conn", "Conn A 3 a", 83.25, 42.19, 121.06, "Orbital drop preparation & CMDR Jameson debrief"),

        // Iconic Historic & Lore Beacons
        new("lore-voyager", "Historic Beacon", "Voyager 1 & 2 Probes", "Sol", "Outer Sol", 0.0, 0.0, 0.0, "Golden Record probes ~2.1M Ls past Persephone"),
        new("lore-jameson-crash", "Historic Beacon", "CMDR Jameson Crash Site", "HIP 12099", "HIP 12099 1 b", -117.16, -83.16, -222.38, "Wrecked Cobra Mk III & iconic INRA betrayal logs"),
        new("lore-davs-hope", "Historic Beacon", "Dav's Hope", "Hyades Sector DR-V c2-23", "A 5", 50.81, -138.66, -32.63, "Abandoned mining settlement with 6 audio logs"),
        new("lore-hutton", "Historic Beacon", "Hutton Orbital", "Alpha Centauri", "Proxima Centauri", 3.03, -0.09, 3.16, "0.22 LY supercruise rite of passage (Free Anaconda mug)"),
        new("lore-zurara", "Historic Beacon", "Formidine Rift Zurara", "Syreadiae JX-F c0", "Syreadiae JX-F c0 1", -4694.81, -44.28, -9437.44, "Formidine Rift conspiracy megaship wreck"),
        new("lore-guardian-struct", "Historic Beacon", "Guardian Module Ruins", "Synuefe NL-N c23-4", "B 3", 232.16, -158.13, -720.03, "Primary Guardian Module Blueprint structure"),
        new("lore-sacaqawea", "Historic Beacon", "Sagittarius A* Black Hole", "Sagittarius A*", "Core", 25.22, -20.91, 25899.97, "Supermassive heart of the Milky Way"),
        new("lore-beagle", "Historic Beacon", "Beagle Point", "Beagle Point", "Beacon", -1111.56, -134.22, 65269.75, "Legendary 65,279 LY Distant Worlds terminus")
    ];
}
