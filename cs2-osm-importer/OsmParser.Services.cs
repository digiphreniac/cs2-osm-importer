using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Mathematics;

namespace cs2_osm_importer
{
    /// <summary>
    /// OSM public services (schools, colleges and universities, hospitals and clinics, cemeteries, fire and police
    /// stations, prisons, town halls, post offices) for OsmImportSystem.Services, which places each as the best-fitting
    /// vanilla service building. Read in the zoning pass (ReadZoneAreas), which already walks every building.
    ///
    /// A service is mapped as a site (school grounds, a hospital campus), as a building, or as a point inside a
    /// building, and often as several at once. One service is kept per site; a building or point inside a site of the
    /// same family, or within ServiceMergeMeters of a kept one, is the same service. A point outside any building has no
    /// outline to fit a building into and is left out.
    /// </summary>
    internal static partial class OsmParser
    {
        private const float ServiceMergeMeters = 60f;
        // Neighbouring buildings within this distance of a service building are kept as obstacles for the fit test.
        private const float ServiceObstacleMeters = 200f;

        internal static OsmServiceGroup ServiceGroup(OsmServiceKind kind)
        {
            switch (kind)
            {
                case OsmServiceKind.ElementarySchool:
                case OsmServiceKind.HighSchool:
                case OsmServiceKind.College:
                case OsmServiceKind.University:
                    return OsmServiceGroup.Education;
                case OsmServiceKind.Hospital:
                case OsmServiceKind.Clinic:
                case OsmServiceKind.Cemetery:
                    return OsmServiceGroup.Health;
                case OsmServiceKind.FireStation:
                case OsmServiceKind.PoliceStation:
                case OsmServiceKind.Prison:
                    return OsmServiceGroup.FirePolice;
                case OsmServiceKind.WastewaterPlant:
                case OsmServiceKind.WaterWorks:
                case OsmServiceKind.WaterPumpingStation:
                case OsmServiceKind.WaterTower:
                case OsmServiceKind.PowerPlantGas:
                case OsmServiceKind.PowerPlantCoal:
                case OsmServiceKind.PowerPlantNuclear:
                case OsmServiceKind.PowerPlantSolar:
                case OsmServiceKind.WindTurbine:
                    return OsmServiceGroup.Utilities;
                case OsmServiceKind.BusDepot:
                case OsmServiceKind.TramDepot:
                case OsmServiceKind.SubwayYard:
                    return OsmServiceGroup.Transit;
                default:
                    return OsmServiceGroup.AdminPost;
            }
        }

        /// <summary>Kinds that are the same service when one lies inside or next to another (a school building in school grounds).</summary>
        private static int ServiceFamily(OsmServiceKind kind)
        {
            switch (kind)
            {
                case OsmServiceKind.ElementarySchool:
                case OsmServiceKind.HighSchool:
                    return 0;
                case OsmServiceKind.College:
                case OsmServiceKind.University:
                    return 1;
                case OsmServiceKind.Hospital:
                case OsmServiceKind.Clinic:
                    return 2;
                default:
                    return 10 + (int)kind;
            }
        }

        private static OsmServiceKind? ServiceKindOf(Dictionary<string, string> tags)
        {
            tags.TryGetValue("amenity", out var amenity);
            tags.TryGetValue("building", out var building);
            tags.TryGetValue("healthcare", out var healthcare);
            switch (amenity)
            {
                case "school": return SchoolLevel(tags);
                case "college": return OsmServiceKind.College;
                case "university": return OsmServiceKind.University;
                case "hospital": return OsmServiceKind.Hospital;
                case "clinic": return OsmServiceKind.Clinic;
                case "grave_yard": return OsmServiceKind.Cemetery;
                case "fire_station": return OsmServiceKind.FireStation;
                case "police": return OsmServiceKind.PoliceStation;
                case "prison": return OsmServiceKind.Prison;
                case "townhall": return OsmServiceKind.TownHall;
                case "post_office": return OsmServiceKind.PostOffice;
            }
            if (amenity != null)
                return null; // another amenity in a school-typed building (a cafe) is not the school
            if (UtilityKindOf(tags) is OsmServiceKind utility)
                return utility;
            if (healthcare == "hospital") return OsmServiceKind.Hospital;
            if (healthcare == "clinic") return OsmServiceKind.Clinic;
            if (tags.TryGetValue("landuse", out var landuse) && landuse == "cemetery") return OsmServiceKind.Cemetery;
            switch (building)
            {
                case "school": return SchoolLevel(tags);
                case "university": return OsmServiceKind.University;
                case "college": return OsmServiceKind.College;
                case "hospital": return OsmServiceKind.Hospital;
                case "fire_station": return OsmServiceKind.FireStation;
            }
            return null;
        }

        /// <summary>
        /// Water, sewage and power facilities with a vanilla building: treatment plants, water works, water pumping
        /// stations and towers, power plants by fuel, wind turbines. Pump stations that pump sewage have no vanilla
        /// building (a sewage outlet only works on a shore) and are left out; solar panels on roofs are too many and too
        /// small, so only solar power plants are kept.
        /// </summary>
        private static OsmServiceKind? UtilityKindOf(Dictionary<string, string> tags)
        {
            tags.TryGetValue("man_made", out var manMade);
            switch (manMade)
            {
                case "wastewater_plant": return OsmServiceKind.WastewaterPlant;
                case "water_works": return OsmServiceKind.WaterWorks;
                case "water_tower": return OsmServiceKind.WaterTower;
                case "pumping_station":
                    return tags.TryGetValue("substance", out var substance) && substance == "water" ? OsmServiceKind.WaterPumpingStation : (OsmServiceKind?)null;
            }
            tags.TryGetValue("power", out var power);
            if (power != "plant" && power != "generator")
                return null;
            if (!tags.TryGetValue(power == "plant" ? "plant:source" : "generator:source", out var source) || string.IsNullOrEmpty(source))
                return null;
            var sources = source.Split(';').Select(s => s.Trim().ToLowerInvariant()).ToList();
            if (power == "generator")
                return sources.Contains("wind") ? OsmServiceKind.WindTurbine : (OsmServiceKind?)null;
            if (sources.Contains("nuclear")) return OsmServiceKind.PowerPlantNuclear;
            if (sources.Contains("coal")) return OsmServiceKind.PowerPlantCoal;
            if (sources.Contains("gas") || sources.Contains("oil") || sources.Contains("diesel")) return OsmServiceKind.PowerPlantGas;
            if (sources.Contains("solar")) return OsmServiceKind.PowerPlantSolar;
            return null;
        }

        /// <summary>
        /// A utility mapped as a point outside any building has no outline: it gets a square of grounds around the point
        /// for the vanilla building to fit into.
        /// </summary>
        private static List<float2> UtilityPointGrounds(OsmServiceKind kind, float2 p)
        {
            var half = kind == OsmServiceKind.WaterTower || kind == OsmServiceKind.WaterPumpingStation || kind == OsmServiceKind.WindTurbine ? 30f : 70f;
            return new List<float2> { p + new float2(-half, -half), p + new float2(half, -half), p + new float2(half, half), p + new float2(-half, half) };
        }

        /// <summary>
        /// CS2 has elementary schools (children) and high schools (teens). Middle and secondary schools (ISCED 2-3, or
        /// "High", "Middle", "Junior", "Secondary" in the name) are high schools; the rest, K-8 included, elementary.
        /// </summary>
        private static OsmServiceKind SchoolLevel(Dictionary<string, string> tags)
        {
            if (tags.TryGetValue("isced:level", out var isced) && !string.IsNullOrEmpty(isced))
            {
                var levels = isced.Split(';', ',', '-').Select(x => x.Trim()).ToList();
                if (!levels.Contains("0") && !levels.Contains("1") && (levels.Contains("2") || levels.Contains("3")))
                    return OsmServiceKind.HighSchool;
                if (levels.Contains("0") || levels.Contains("1"))
                    return OsmServiceKind.ElementarySchool;
            }
            tags.TryGetValue("name", out var name);
            name = name ?? string.Empty;
            if (name.IndexOf("Elementary", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("Primary", StringComparison.OrdinalIgnoreCase) >= 0 || name.IndexOf("K-8", StringComparison.OrdinalIgnoreCase) >= 0)
                return OsmServiceKind.ElementarySchool;
            foreach (var word in new[] { "High", "Middle", "Junior", "Secondary" })
                if (name.IndexOf(word, StringComparison.OrdinalIgnoreCase) >= 0)
                    return OsmServiceKind.HighSchool;
            return OsmServiceKind.ElementarySchool;
        }

        private sealed class ServiceCandidate
        {
            public long Id;
            public OsmServiceKind Kind;
            public string Name;
            public bool IsSite;
            public List<float2> Ring;
            public float Area;
            public float2 Centroid;
            public OsmZoneArea Building; // the host building of a building or point feature
        }

        /// <summary>Merges the candidates into one per service and adds them to the document with their obstacles.</summary>
        private static void BuildServiceAreas(List<ServiceCandidate> candidates, List<OsmZoneArea> buildings, OsmDocument document, int pointsWithoutBuilding)
        {
            var sites = candidates.Where(c => c.IsSite).OrderByDescending(c => c.Area).ToList();
            var keptSites = new List<ServiceCandidate>();
            foreach (var s in sites)
                if (!keptSites.Any(k => ServiceFamily(k.Kind) == ServiceFamily(s.Kind) && ParkingGeometry.Contains(k.Ring, s.Centroid)))
                    keptSites.Add(s);

            // Buildings and points: larger first, so a campus's main building stands for it.
            var kept = new List<ServiceCandidate>(keptSites);
            var merged = 0;
            foreach (var c in candidates.Where(c => !c.IsSite).OrderByDescending(c => c.Area))
            {
                var family = ServiceFamily(c.Kind);
                if (keptSites.Any(k => ServiceFamily(k.Kind) == family && ParkingGeometry.Contains(k.Ring, c.Centroid)) ||
                    kept.Any(k => !k.IsSite && ServiceFamily(k.Kind) == family && math.distance(k.Centroid, c.Centroid) < ServiceMergeMeters))
                {
                    merged++;
                    continue;
                }
                kept.Add(c);
            }

            // Obstacles for building features: the other buildings around (they stand on the neighbouring lots).
            const float cell = 64f;
            var grid = new Dictionary<(int, int), List<OsmZoneArea>>();
            (int, int) Key(float2 p) => ((int)math.floor(p.x / cell), (int)math.floor(p.y / cell));
            foreach (var b in buildings)
            {
                var k = Key(ParkingGeometry.Centroid(b.Ring));
                if (!grid.TryGetValue(k, out var list))
                    grid[k] = list = new List<OsmZoneArea>();
                list.Add(b);
            }

            var counts = new Dictionary<OsmServiceKind, int>();
            foreach (var c in kept)
            {
                var area = new OsmServiceArea { Id = c.Id, Kind = c.Kind, Name = c.Name ?? string.Empty, IsSite = c.IsSite };
                area.Ring.AddRange(c.Ring);
                if (!c.IsSite)
                {
                    var (x0, y0) = Key(c.Centroid - ServiceObstacleMeters);
                    var (x1, y1) = Key(c.Centroid + ServiceObstacleMeters);
                    for (var x = x0; x <= x1; x++)
                    for (var y = y0; y <= y1; y++)
                        if (grid.TryGetValue((x, y), out var list))
                            foreach (var b in list)
                                if (!ReferenceEquals(b, c.Building))
                                    area.Obstacles.Add(b.Ring);
                }
                document.ServiceAreas.Add(area);
                counts[c.Kind] = counts.TryGetValue(c.Kind, out var n) ? n + 1 : 1;
            }

            Mod.log.Info($"Services: {kept.Count} public services ({string.Join(", ", counts.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}"))}); " +
                         $"{keptSites.Count} as sites, {merged} more buildings or points merged into them, {pointsWithoutBuilding} points outside any building left out.");
        }
    }
}
