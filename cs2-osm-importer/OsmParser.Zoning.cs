using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using Unity.Mathematics;

namespace cs2_osm_importer
{
    /// <summary>
    /// What OSM records about the land along the streets, turned into the zone each piece implies. OSM has no zoning
    /// itself; this reads what is built there instead:
    /// - building footprints by type (house, apartments, retail, office, warehouse...), with their floor count and
    ///   footprint size for density (floor counts are rarely tagged: 3% of Seattle's buildings);
    /// - shops, offices and businesses mapped as points inside a building (a shop in an apartment block: mixed use);
    /// - land-use areas (landuse=residential/commercial/retail/industrial) for buildings with no type and for land
    ///   without buildings;
    /// - land that must stay unzoned: schools, hospitals, churches, parks, cemeteries, rail land, water.
    /// Generation then zones each roadside zone cell from the footprint or area behind it (OsmImportSystem.Zoning).
    /// </summary>
    internal static partial class OsmParser
    {
        // Tags kept on building ways read only for zoning.
        private static readonly HashSet<string> ZoningTagKeys = new HashSet<string>(StringComparer.Ordinal)
        {
            "building", "building:levels", "height", "amenity", "shop", "office", "craft", "building:use", "tourism",
            "healthcare", "religion", "name", "isced:level",
        };

        // Density from footprint size and floors, where the type alone does not tell. Medians on Seattle: house
        // 132 m2, apartments 527 m2 (4 floors), office 1469 m2.
        private const float ZoneHighLevels = 7f;
        private const float ZoneCommercialHighLevels = 5f;
        private const float ZoneApartmentHighArea = 2500f;
        private const float ZoneCommercialHighArea = 4000f;
        private const float ZoneOfficeHighArea = 3000f;
        // A building with no type in a residential area: a house below this footprint, apartments above.
        private const float ZoneHouseMaxArea = 300f;
        // Buildings smaller than this (sheds, garages, kiosks) say nothing about the land around them.
        private const float ZoneMinBuildingArea = 30f;
        // Buildings that keep their land unzoned (schools...) only do so from this footprint; smaller ones are ignored.
        private const float ZoneNoZoneMinArea = 150f;
        // A mapped campus building at least this big (m2) is a place for an office building.
        private const float CampusHallMinArea = 250f;

        private static readonly HashSet<string> LowHouseTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "house", "detached", "semidetached_house", "bungalow", "cabin", "farm", "static_caravan", "houseboat",
        };

        private static readonly HashSet<string> RowHouseTypes = new HashSet<string>(StringComparer.Ordinal) { "terrace", "townhouse" };

        private static readonly HashSet<string> ApartmentTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "apartments", "residential", "dormitory", "condominium",
        };

        private static readonly HashSet<string> CommercialTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "retail", "commercial", "supermarket", "kiosk", "hotel", "mall", "shop", "store",
        };

        private static readonly HashSet<string> IndustrialTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "industrial", "warehouse", "manufacture", "factory", "hangar", "storage_tank", "silo", "depot",
        };

        // Buildings whose land is not zoned: public services, worship, transport, sports, utility structures.
        private static readonly HashSet<string> NoZoneBuildingTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "school", "university", "college", "kindergarten", "hospital", "church", "cathedral", "chapel", "mosque",
            "synagogue", "temple", "shrine", "religious", "civic", "public", "government", "fire_station",
            "train_station", "transportation", "stadium", "sports_hall", "sports_centre", "grandstand", "pavilion",
            "parking", "museum", "library", "military", "prison", "power", "substation", "water_tower", "bridge",
        };

        // Buildings that say nothing about the land (outbuildings, roofs, ruins).
        private static readonly HashSet<string> IgnoredBuildingTypes = new HashSet<string>(StringComparer.Ordinal)
        {
            "garage", "garages", "carport", "shed", "roof", "hut", "greenhouse", "ruins", "construction", "toilets",
            "boathouse", "container", "service", "no",
        };

        // amenity values that are public land (on a building or as an area).
        private static readonly HashSet<string> NoZoneAmenities = new HashSet<string>(StringComparer.Ordinal)
        {
            "school", "university", "college", "kindergarten", "hospital", "clinic", "place_of_worship", "library",
            "fire_station", "police", "townhall", "courthouse", "community_centre", "social_facility", "prison",
            "grave_yard", "parking", "bus_station", "ferry_terminal", "post_office", "arts_centre",
        };

        // amenity values that are businesses: commercial land.
        private static readonly HashSet<string> CommercialAmenities = new HashSet<string>(StringComparer.Ordinal)
        {
            "restaurant", "cafe", "bar", "pub", "fast_food", "bank", "pharmacy", "fuel", "marketplace", "cinema",
            "nightclub", "ice_cream", "food_court", "car_wash", "car_rental", "biergarten", "theatre", "veterinary",
            "dentist", "doctors", "bureau_de_change", "money_transfer",
        };

        private static void ReadZoneAreas(XmlDocument xml, XmlNodeList wayElements, List<BuildingWay> buildingWays,
            Dictionary<long, GeoNode> nodes, HashSet<long> roadNodeIds, OsmDocument document, OsmImportOptions options)
        {
            var scale = options.ScaleFactor;
            var projected = new HashSet<long>(roadNodeIds);
            float2? Position(long nodeId)
            {
                if (!nodes.TryGetValue(nodeId, out var node))
                    return null;
                if (projected.Add(nodeId))
                    Project(node, document.CenterLat, document.CenterLon);
                return new float2((float)(node.X * scale), (float)(node.Y * scale));
            }

            List<float2> Ring(List<long> ids)
            {
                var points = new List<float2>(ids.Count);
                foreach (var id in ids)
                {
                    var p = Position(id);
                    if (p.HasValue && (points.Count == 0 || math.distancesq(points[points.Count - 1], p.Value) > 0.01f))
                        points.Add(p.Value);
                }
                while (points.Count > 1 && math.distancesq(points[0], points[points.Count - 1]) <= 0.01f)
                    points.RemoveAt(points.Count - 1);
                if (points.Count < 3)
                    return null;
                if (ParkingGeometry.SignedArea(points) < 0f)
                    points.Reverse();
                return points;
            }

            // 1. Land-use areas and unzoned land (ways and multipolygons).
            var landuse = new List<OsmZoneArea>();
            void AddArea(long id, OsmZoneKind kind, List<float2> ring, Dictionary<string, string> areaTags)
            {
                if (ring == null)
                    return;
                var area = new OsmZoneArea { Id = id, Kind = kind, IsBuilding = false, AreaSquareMeters = ParkingGeometry.SignedArea(ring), Campus = IsCampus(areaTags) };
                area.Ring.AddRange(ring);
                landuse.Add(area);
            }

            // Public services (OsmParser.Services): sites here, buildings and points below.
            var services = new List<ServiceCandidate>();
            void AddServiceSite(long id, OsmServiceKind kind, Dictionary<string, string> tags, List<float2> ring)
            {
                if (ring == null)
                    return;
                tags.TryGetValue("name", out var name);
                services.Add(new ServiceCandidate { Id = id, Kind = kind, Name = name, IsSite = true, Ring = ring, Area = ParkingGeometry.SignedArea(ring), Centroid = ParkingGeometry.Centroid(ring) });
            }

            var buildingElements = new List<BuildingWay>();
            Dictionary<long, XmlElement> wayById = null;
            foreach (XmlElement wayElement in wayElements)
            {
                var tags = ReadTags(wayElement);
                var ids = ReadNodeRefs(wayElement);
                if (ids.Count < 4 || ids[0] != ids[ids.Count - 1])
                    continue;
                var id = ReadLong(wayElement, "id");
                // A building that also has a used key (amenity=school, man_made...).
                if (tags.TryGetValue("building", out var b) && b != "no")
                {
                    buildingElements.Add(new BuildingWay { Id = id, Refs = ids, Tags = tags });
                    continue;
                }
                if (LandZoneKind(tags) is OsmZoneKind kind)
                    AddArea(id, kind, Ring(ids), tags);
                if (ServiceKindOf(tags) is OsmServiceKind serviceKind)
                    AddServiceSite(id, serviceKind, tags, Ring(ids));
            }

            var relations = xml.SelectNodes("/osm/relation");
            if (relations != null)
            {
                foreach (XmlElement relation in relations)
                {
                    var tags = ReadTags(relation);
                    if (!tags.TryGetValue("type", out var type) || type != "multipolygon")
                        continue;
                    var isBuilding = tags.TryGetValue("building", out var b) && b != "no";
                    var landKind = isBuilding ? null : LandZoneKind(tags);
                    var serviceKind = isBuilding ? null : ServiceKindOf(tags);
                    if (!isBuilding && landKind == null && serviceKind == null)
                        continue;
                    if (wayById == null)
                    {
                        wayById = new Dictionary<long, XmlElement>();
                        foreach (XmlElement w in wayElements)
                            wayById[ReadLong(w, "id")] = w;
                    }
                    var outerParts = new List<List<long>>();
                    foreach (XmlElement member in relation.SelectNodes("member"))
                    {
                        if (member.GetAttribute("type") != "way" || member.GetAttribute("role") == "inner")
                            continue;
                        if (wayById.TryGetValue(ReadLong(member, "ref"), out var memberWay))
                            outerParts.Add(ReadNodeRefs(memberWay));
                    }
                    var relationId = ReadLong(relation, "id");
                    foreach (var ring in AssembleRings(outerParts))
                    {
                        if (isBuilding)
                            buildingElements.Add(new BuildingWay { Id = relationId, Refs = ring, Tags = tags });
                        else
                        {
                            if (landKind != null)
                                AddArea(relationId, landKind.Value, Ring(ring), tags);
                            if (serviceKind != null)
                                AddServiceSite(relationId, serviceKind.Value, tags, Ring(ring));
                        }
                    }
                }
            }

            // Land-use lookup for buildings with no type: the smallest area containing the point.
            var landIndex = new ZoneAreaIndex(landuse);

            // 2. Businesses mapped as points (shops, offices, restaurants), found inside buildings below; services too.
            var pois = new List<(float2 Position, bool Office)>();
            var servicePoints = new List<(long Id, OsmServiceKind Kind, string Name, float2 Position)>();
            foreach (var pair in nodes)
            {
                var t = pair.Value.Tags;
                if (ReferenceEquals(t, GeoNode.NoTags))
                    continue;
                if (ServiceKindOf(t) is OsmServiceKind pointKind && Position(pair.Key) is float2 sp)
                {
                    t.TryGetValue("name", out var pointName);
                    servicePoints.Add((pair.Key, pointKind, pointName, sp));
                }
                var office = t.ContainsKey("office");
                if (!office && !t.ContainsKey("shop") && !t.ContainsKey("craft") &&
                    !(t.TryGetValue("amenity", out var a) && CommercialAmenities.Contains(a)))
                    continue;
                if (Position(pair.Key) is float2 p)
                    pois.Add((p, office));
            }

            // 3. Buildings.
            var buildings = new List<(OsmZoneArea Area, Dictionary<string, string> Tags, float Levels)>();
            foreach (var w in buildingWays.Concat(buildingElements))
            {
                var ring = Ring(w.Refs);
                if (ring == null)
                    continue;
                var area = ParkingGeometry.SignedArea(ring);
                if (area < ZoneMinBuildingArea)
                    continue;
                var z = new OsmZoneArea { Id = w.Id, IsBuilding = true, AreaSquareMeters = area, Campus = IsCampus(w.Tags) };
                z.Ring.AddRange(ring);
                buildings.Add((z, w.Tags, Levels(w.Tags)));
            }

            var buildingIndex = new ZoneAreaIndex(buildings.Select(x => x.Area).ToList());
            var poiCount = new Dictionary<OsmZoneArea, (int Shops, int Offices)>();
            foreach (var (p, office) in pois)
            {
                var host = buildingIndex.Find(p);
                if (host == null)
                    continue;
                poiCount.TryGetValue(host, out var c);
                poiCount[host] = office ? (c.Shops, c.Offices + 1) : (c.Shops + 1, c.Offices);
            }

            // Services mapped on buildings, and points inside one (the building is their outline).
            foreach (var (area, tags, _) in buildings)
                if (ServiceKindOf(tags) is OsmServiceKind buildingKind)
                {
                    tags.TryGetValue("name", out var buildingName);
                    services.Add(new ServiceCandidate { Id = area.Id, Kind = buildingKind, Name = buildingName, Ring = area.Ring, Area = area.AreaSquareMeters, Centroid = ParkingGeometry.Centroid(area.Ring), Building = area });
                }
            var pointsWithoutBuilding = 0;
            foreach (var (id, kind, name, p) in servicePoints)
            {
                var host = buildingIndex.Find(p);
                if (host == null)
                {
                    if (ServiceGroup(kind) == OsmServiceGroup.Utilities)
                    {
                        // Real positions matter for utilities: give the point grounds to fit its building in.
                        var grounds = UtilityPointGrounds(kind, p);
                        services.Add(new ServiceCandidate { Id = id, Kind = kind, Name = name, IsSite = true, Ring = grounds, Area = ParkingGeometry.SignedArea(grounds), Centroid = p });
                        continue;
                    }
                    pointsWithoutBuilding++;
                    continue;
                }
                services.Add(new ServiceCandidate { Id = id, Kind = kind, Name = name, Ring = host.Ring, Area = host.AreaSquareMeters, Centroid = ParkingGeometry.Centroid(host.Ring), Building = host });
            }
            BuildServiceAreas(services, buildings.Select(x => x.Area).ToList(), document, pointsWithoutBuilding);

            // Each mapped campus building is a place for an office building (ZoneCampuses places them where a street is in reach).
            var halls = 0;
            foreach (var (area, tags, _) in buildings)
            {
                if (!area.Campus || area.AreaSquareMeters < CampusHallMinArea)
                    continue;
                tags.TryGetValue("name", out var hallName);
                var hall = new OsmServiceArea { Id = area.Id, Kind = OsmServiceKind.CampusOffice, Name = hallName ?? string.Empty, IsSite = false };
                hall.Ring.AddRange(area.Ring);
                document.ServiceAreas.Add(hall);
                halls++;
            }
            if (halls > 0)
                Mod.log.Info($"Services: {halls} campus buildings kept as places for office buildings.");

            var counts = new Dictionary<OsmZoneKind, int>();
            var unknown = 0;
            foreach (var (area, tags, levels) in buildings)
            {
                poiCount.TryGetValue(area, out var hosted);
                var land = landIndex.Find(ParkingGeometry.Centroid(area.Ring));
                var kind = ClassifyBuilding(tags, area.AreaSquareMeters, levels, hosted.Shops, hosted.Offices, land?.Kind);
                if (kind == null)
                {
                    unknown++;
                    continue;
                }
                if (kind == OsmZoneKind.NoZone && area.AreaSquareMeters < ZoneNoZoneMinArea)
                    continue;
                area.Kind = kind.Value;
                document.ZoneAreas.Add(area);
                counts[kind.Value] = counts.TryGetValue(kind.Value, out var n) ? n + 1 : 1;
            }
            document.ZoneAreas.AddRange(landuse);

            Mod.log.Info($"Zoning: {buildings.Count} buildings read, {buildings.Count - unknown} with a zone (" +
                         string.Join(", ", counts.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}")) +
                         $"), {unknown} with no use recorded; {landuse.Count} land-use areas, {pois.Count} shop/office points.");
        }

        /// <summary>A university or college building or grounds (not a school): the land ZoneCampuses zones for offices.</summary>
        private static bool IsCampus(Dictionary<string, string> tags)
        {
            if (tags.TryGetValue("amenity", out var amenity) && (amenity == "university" || amenity == "college"))
                return true;
            return tags.TryGetValue("building", out var building) && (building == "university" || building == "college");
        }

        private static float Levels(Dictionary<string, string> tags)
        {
            if (tags.TryGetValue("building:levels", out var l) &&
                float.TryParse(l, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var levels) && levels > 0f)
                return levels;
            if (tags.TryGetValue("height", out var h))
            {
                var text = h.Replace("m", string.Empty).Trim();
                if (float.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var meters) && meters > 0f)
                    return math.max(1f, math.round(meters / 3.2f));
            }
            return 0f;
        }

        /// <summary>The zone a land-use or other area implies, or null when it says nothing.</summary>
        private static OsmZoneKind? LandZoneKind(Dictionary<string, string> tags)
        {
            if (tags.TryGetValue("landuse", out var landuse))
            {
                switch (landuse)
                {
                    case "residential": return OsmZoneKind.ResidentialLow;
                    case "commercial": case "retail": return OsmZoneKind.CommercialLow;
                    case "industrial": case "port": return OsmZoneKind.Industrial;
                    case "railway": case "cemetery": case "military": case "religious": case "education":
                    case "grass": case "forest": case "recreation_ground": case "village_green": case "allotments":
                    case "meadow": case "basin": case "reservoir": case "landfill": case "quarry": case "garages":
                        return OsmZoneKind.NoZone;
                }
            }
            if (tags.TryGetValue("amenity", out var amenity) && NoZoneAmenities.Contains(amenity))
                return OsmZoneKind.NoZone;
            if (tags.TryGetValue("leisure", out var leisure) &&
                (leisure == "park" || leisure == "pitch" || leisure == "playground" || leisure == "golf_course" ||
                 leisure == "garden" || leisure == "nature_reserve" || leisure == "stadium" || leisure == "track" ||
                 leisure == "sports_centre" || leisure == "marina"))
                return OsmZoneKind.NoZone;
            if (tags.TryGetValue("natural", out var natural) && (natural == "water" || natural == "wood" || natural == "wetland"))
                return OsmZoneKind.NoZone;
            return null;
        }

        /// <summary>The zone a building implies, or null when nothing recorded tells (neighbours may fill it in).</summary>
        private static OsmZoneKind? ClassifyBuilding(Dictionary<string, string> tags, float area, float levels,
            int shops, int offices, OsmZoneKind? land)
        {
            tags.TryGetValue("building", out var type);
            type = type ?? "yes";
            tags.TryGetValue("amenity", out var amenity);
            if (IgnoredBuildingTypes.Contains(type))
                return null;
            if (NoZoneBuildingTypes.Contains(type) ||
                (amenity != null && NoZoneAmenities.Contains(amenity)) ||
                tags.ContainsKey("religion") || tags.ContainsKey("healthcare"))
                return OsmZoneKind.NoZone;

            bool High(float highLevels, float highArea) => levels > 0f ? levels >= highLevels : area >= highArea;
            OsmZoneKind Commercial() => High(ZoneCommercialHighLevels, ZoneCommercialHighArea) ? OsmZoneKind.CommercialHigh : OsmZoneKind.CommercialLow;
            OsmZoneKind Office() => High(ZoneCommercialHighLevels, ZoneOfficeHighArea) ? OsmZoneKind.OfficeHigh : OsmZoneKind.OfficeLow;
            OsmZoneKind Apartments()
            {
                if (High(ZoneHighLevels, ZoneApartmentHighArea))
                    return OsmZoneKind.ResidentialHigh;
                return shops > 0 ? OsmZoneKind.ResidentialMixed : OsmZoneKind.ResidentialMedium;
            }

            if (LowHouseTypes.Contains(type))
                return OsmZoneKind.ResidentialLow;
            if (RowHouseTypes.Contains(type))
                return OsmZoneKind.ResidentialRow;
            if (ApartmentTypes.Contains(type))
                return type == "residential" && area < ZoneHouseMaxArea && levels <= 2f ? OsmZoneKind.ResidentialLow : Apartments();
            if (type == "office" || tags.ContainsKey("office") || (offices > 0 && offices >= shops))
                return Office();
            if (CommercialTypes.Contains(type) || tags.ContainsKey("shop") || tags.ContainsKey("craft") || shops > 0 ||
                (amenity != null && CommercialAmenities.Contains(amenity)) ||
                (tags.TryGetValue("tourism", out var tourism) && (tourism == "hotel" || tourism == "motel" || tourism == "hostel")))
                return Commercial();
            if (IndustrialTypes.Contains(type))
                return OsmZoneKind.Industrial;

            // No type: the land-use area around it.
            switch (land)
            {
                case OsmZoneKind.ResidentialLow:
                    if (levels > 0f)
                        return levels <= 2f ? OsmZoneKind.ResidentialLow : Apartments();
                    return area < ZoneHouseMaxArea ? OsmZoneKind.ResidentialLow : Apartments();
                case OsmZoneKind.CommercialLow:
                    return Commercial();
                case OsmZoneKind.Industrial:
                    return OsmZoneKind.Industrial;
                default:
                    return null;
            }
        }

        /// <summary>Areas on a 64 m grid; Find returns the smallest area containing a point.</summary>
        internal sealed class ZoneAreaIndex
        {
            private const float Cell = 64f;
            private readonly Dictionary<(int, int), List<OsmZoneArea>> _grid = new Dictionary<(int, int), List<OsmZoneArea>>();

            public ZoneAreaIndex(IEnumerable<OsmZoneArea> areas)
            {
                foreach (var a in areas)
                {
                    var lo = a.Ring[0];
                    var hi = a.Ring[0];
                    foreach (var p in a.Ring)
                    {
                        lo = math.min(lo, p);
                        hi = math.max(hi, p);
                    }
                    for (var x = (int)math.floor(lo.x / Cell); x <= (int)math.floor(hi.x / Cell); x++)
                        for (var z = (int)math.floor(lo.y / Cell); z <= (int)math.floor(hi.y / Cell); z++)
                        {
                            if (!_grid.TryGetValue((x, z), out var list))
                                _grid[(x, z)] = list = new List<OsmZoneArea>();
                            list.Add(a);
                        }
                }
            }

            public OsmZoneArea Find(float2 p, Func<OsmZoneArea, bool> filter = null)
            {
                if (!_grid.TryGetValue(((int)math.floor(p.x / Cell), (int)math.floor(p.y / Cell)), out var list))
                    return null;
                OsmZoneArea best = null;
                foreach (var a in list)
                {
                    if ((best != null && a.AreaSquareMeters >= best.AreaSquareMeters) || (filter != null && !filter(a)))
                        continue;
                    if (ParkingGeometry.Contains(a.Ring, p))
                        best = a;
                }
                return best;
            }
        }
    }
}
