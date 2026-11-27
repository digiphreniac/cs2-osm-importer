using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Xml;
using Unity.Mathematics;

namespace cs2_osm_importer
{
    /// <summary>
    /// OSM public transport for the "Public transport" generate option: where passengers board and the lines that serve
    /// them. Read from both tagging schemes in use:
    ///
    /// Stops: highway=bus_stop, railway=tram_stop, or public_transport=platform with bus/trolleybus/tram=yes (the place
    /// passengers wait, beside the road or track). A public_transport=stop_position (the point on the road where the
    /// vehicle halts) only counts where no platform of its mode is mapped nearby, since most stops map both.
    ///
    /// Stations: railway=station or railway=halt (station=subway / light_rail / train tells the mode), and
    /// public_transport=station, as nodes or closed ways (taken at their middle). One station is kept per name nearby:
    /// big stations are mapped as an area, a node and a stop_area relation at once.
    ///
    /// Lines: type=route relations with route=bus, trolleybus, tram, light_rail, train or subway. Each relation is one
    /// direction; its stop members (role stop*, else platform*) in order, and its untagged-role way members as the path.
    /// The route_master relation that lists it groups the directions of one line.
    /// </summary>
    internal static partial class OsmParser
    {
        // A stop_position this close to a platform of the same mode is the same stop.
        private const float TransitStopMergeMeters = 40f;
        // A station this close to a kept station of the same name (or any kept station, unnamed) is the same station.
        private const float TransitStationMergeMeters = 300f;

        private static OsmTransitMode? TransitModeOfRoute(string route)
        {
            switch (route)
            {
                case "bus":
                case "trolleybus":
                    return OsmTransitMode.Bus;
                case "tram":
                    return OsmTransitMode.Tram;
                // Light rail is imported as subway track (prefab-mappings.json), so it runs as a subway line.
                case "light_rail":
                case "subway":
                    return OsmTransitMode.Subway;
                case "train":
                    return OsmTransitMode.Train;
                default:
                    return null;
            }
        }

        private static bool TagIs(Dictionary<string, string> tags, string key, string value) =>
            tags.TryGetValue(key, out var v) && string.Equals(v, value, StringComparison.OrdinalIgnoreCase);

        /// <summary>The road or track stop a tagged element is, or null (stations are not stops).</summary>
        private static OsmTransitMode? TransitStopMode(Dictionary<string, string> tags, out bool isStopPosition)
        {
            isStopPosition = false;
            if (TagIs(tags, "highway", "bus_stop"))
                return OsmTransitMode.Bus;
            if (TagIs(tags, "railway", "tram_stop"))
                return OsmTransitMode.Tram;
            var platform = TagIs(tags, "public_transport", "platform");
            isStopPosition = TagIs(tags, "public_transport", "stop_position");
            if (!platform && !isStopPosition)
                return null;
            if (TagIs(tags, "bus", "yes") || TagIs(tags, "trolleybus", "yes"))
                return OsmTransitMode.Bus;
            if (TagIs(tags, "light_rail", "yes") || TagIs(tags, "subway", "yes"))
                return OsmTransitMode.Subway;
            if (TagIs(tags, "tram", "yes"))
                return OsmTransitMode.Tram;
            return null;
        }

        /// <summary>The rail mode of a station element, or null when it is not a station.</summary>
        private static OsmTransitMode? TransitStationMode(Dictionary<string, string> tags)
        {
            var isStation = TagIs(tags, "railway", "station") || TagIs(tags, "railway", "halt") ||
                            TagIs(tags, "public_transport", "station");
            if (!isStation)
                return null;
            // Bus stations and ferry terminals are public_transport=station too; they are not rail.
            if (TagIs(tags, "amenity", "bus_station") || TagIs(tags, "amenity", "ferry_terminal") ||
                (TagIs(tags, "bus", "yes") && !tags.ContainsKey("railway")))
                return null;
            // Light rail runs on subway track in game (see TransitModeOfRoute).
            if (TagIs(tags, "station", "subway") || TagIs(tags, "subway", "yes") ||
                TagIs(tags, "station", "light_rail") || TagIs(tags, "light_rail", "yes"))
                return OsmTransitMode.Subway;
            if (TagIs(tags, "tram", "yes") || TagIs(tags, "station", "tram"))
                return OsmTransitMode.Tram;
            return OsmTransitMode.Train;
        }

        private static void ReadTransit(XmlDocument xml, XmlNodeList wayElements, Dictionary<long, GeoNode> nodes,
            HashSet<long> roadNodeIds, OsmDocument document, OsmImportOptions options)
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

            // Middle of a way's points (a platform or station outline); null when none of its nodes are in the file.
            float2? WayMiddle(XmlElement way)
            {
                var sum = float2.zero;
                var count = 0;
                foreach (var id in ReadNodeRefs(way))
                {
                    if (Position(id) is float2 p)
                    {
                        sum += p;
                        count++;
                    }
                }
                return count > 0 ? sum / count : (float2?)null;
            }

            var waysById = new Dictionary<long, XmlElement>();
            foreach (XmlElement way in wayElements)
                waysById[ReadLong(way, "id")] = way;

            string NameOf(Dictionary<string, string> tags) => tags.TryGetValue("name", out var n) ? n : string.Empty;

            // Stops and stations from tagged nodes and ways.
            var platforms = new List<OsmTransitStop>();
            var stopPositions = new List<OsmTransitStop>();
            var stations = new List<OsmTransitStop>();
            void Take(long id, Dictionary<string, string> tags, float2 position)
            {
                if (TransitStationMode(tags) is OsmTransitMode stationMode)
                {
                    stations.Add(new OsmTransitStop { Id = id, Mode = stationMode, IsStation = true, Name = NameOf(tags), Position = position });
                    return;
                }
                if (TransitStopMode(tags, out var isStopPosition) is OsmTransitMode mode)
                {
                    var stop = new OsmTransitStop { Id = id, Mode = mode, Name = NameOf(tags), Position = position };
                    (isStopPosition ? stopPositions : platforms).Add(stop);
                }
            }

            foreach (var pair in nodes)
            {
                var tags = pair.Value.Tags;
                if (ReferenceEquals(tags, GeoNode.NoTags) || tags.Count == 0)
                    continue;
                if (!tags.ContainsKey("highway") && !tags.ContainsKey("railway") && !tags.ContainsKey("public_transport"))
                    continue;
                if (Position(pair.Key) is float2 p)
                    Take(pair.Key, tags, p);
            }

            foreach (var pair in waysById)
            {
                var tags = ReadTags(pair.Value);
                if (!tags.ContainsKey("highway") && !tags.ContainsKey("railway") && !tags.ContainsKey("public_transport"))
                    continue;
                if (WayMiddle(pair.Value) is float2 p)
                    Take(pair.Key, tags, p);
            }

            document.TransitStops.AddRange(platforms);
            foreach (var stop in stopPositions)
            {
                var merge = TransitStopMergeMeters * scale;
                if (!platforms.Any(p => p.Mode == stop.Mode && math.distancesq(p.Position, stop.Position) <= merge * merge))
                    document.TransitStops.Add(stop);
            }

            // Named stations first, so an unnamed node or area of a named station merges into it rather than the other way.
            var keptStations = new List<OsmTransitStop>();
            foreach (var station in stations.OrderBy(s => string.IsNullOrEmpty(s.Name) ? 1 : 0))
            {
                var merge = TransitStationMergeMeters * scale;
                var same = keptStations.Any(k =>
                    k.Mode == station.Mode &&
                    (string.IsNullOrEmpty(station.Name) || string.Equals(k.Name, station.Name, StringComparison.OrdinalIgnoreCase)) &&
                    math.distancesq(k.Position, station.Position) <= merge * merge);
                if (!same)
                    keptStations.Add(station);
            }
            document.TransitStops.AddRange(keptStations);

            // Lines.
            var relations = xml.SelectNodes("/osm/relation");
            if (relations == null)
                return;
            var masterOf = new Dictionary<long, long>();
            var routeElements = new List<(XmlElement Element, Dictionary<string, string> Tags, OsmTransitMode Mode)>();
            foreach (XmlElement relation in relations)
            {
                var tags = ReadTags(relation);
                if (TagIs(tags, "type", "route_master"))
                {
                    var masterId = ReadLong(relation, "id");
                    foreach (XmlElement member in relation.SelectNodes("member"))
                    {
                        if (member.GetAttribute("type") == "relation" &&
                            long.TryParse(member.GetAttribute("ref"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var routeId))
                            masterOf[routeId] = masterId;
                    }
                    continue;
                }
                if (TagIs(tags, "type", "route") && tags.TryGetValue("route", out var route) && TransitModeOfRoute(route) is OsmTransitMode mode)
                    routeElements.Add((relation, tags, mode));
            }

            foreach (var (element, tags, mode) in routeElements)
            {
                var id = ReadLong(element, "id");
                var line = new OsmTransitRoute
                {
                    Id = id,
                    MasterId = masterOf.TryGetValue(id, out var m) ? m : 0,
                    Mode = mode,
                    Ref = tags.TryGetValue("ref", out var r) ? r : string.Empty,
                    Name = NameOf(tags),
                    Colour = tags.TryGetValue("colour", out var c) ? c : string.Empty,
                    Operator = tags.TryGetValue("operator", out var op) ? op : string.Empty,
                };

                var stopPoints = new List<float2>();
                var platformPoints = new List<float2>();
                foreach (XmlElement member in element.SelectNodes("member"))
                {
                    var role = member.GetAttribute("role") ?? string.Empty;
                    var type = member.GetAttribute("type");
                    if (!long.TryParse(member.GetAttribute("ref"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var refId))
                        continue;
                    float2? point = null;
                    if (type == "node")
                        point = Position(refId);
                    else if (type == "way" && waysById.TryGetValue(refId, out var way))
                        point = role.Length == 0 ? null : WayMiddle(way);

                    if (role.StartsWith("stop", StringComparison.Ordinal))
                    {
                        if (point is float2 p)
                            stopPoints.Add(p);
                    }
                    else if (role.StartsWith("platform", StringComparison.Ordinal))
                    {
                        if (point is float2 p)
                            platformPoints.Add(p);
                    }
                    else if (role.Length == 0 && type == "way")
                    {
                        line.WayIds.Add(refId);
                    }
                }

                // Older (PTv1) routes list only stop nodes or only platforms; take whichever the relation has more of.
                line.Stops.AddRange(stopPoints.Count >= platformPoints.Count ? stopPoints : platformPoints);
                // A line needs two stops to run between; the members outside the file (a cropped extract) leave fewer.
                if (line.Stops.Count >= 2)
                    document.TransitRoutes.Add(line);
            }

            ReadTransitDepots(xml, waysById, Position, document);
        }

        // Words in a depot's name that say it keeps buses or trams (not school buses, trucks or a phone company's vans).
        private static readonly string[] TransitDepotNameWords =
        {
            "transit base", "bus base", "metro base", "bus depot", "bus garage", "tram depot", "streetcar", "carbarn",
            "car barn", "operations and maintenance facility", "busdepot", "stelplaats", "betriebshof", "remise",
        };
        private static readonly string[] TramDepotNameWords = { "streetcar", "tram", "carbarn", "car barn", "remise" };
        private static readonly string[] LightRailDepotNameWords = { "light rail", "link", "subway", "metro rail", "u-bahn" };
        private static readonly string[] SchoolWords = { "school", "student", "pupil" };

        private static bool HasAny(string text, string[] words) => words.Any(w => text.IndexOf(w, StringComparison.OrdinalIgnoreCase) >= 0);

        /// <summary>
        /// The kind of transit depot a mapped area is, or null. OSM has no reliable depot tag (amenity=bus_depot and
        /// landuse=depot are almost unused; industrial=depot is mostly school-bus, truck and utility yards), so an area
        /// counts only with evidence it keeps public transport vehicles: a transit depot name ("Metro Ryerson Base",
        /// "Sound Transit Link Operations and Maintenance Facility Central"), or a depot tag together with bus/tram=yes or
        /// the operator of an OSM line. School transport is never a transit depot.
        /// </summary>
        private static OsmServiceKind? TransitDepotKind(Dictionary<string, string> tags, HashSet<string> lineOperators)
        {
            if (tags.ContainsKey("building") || tags.ContainsKey("highway") || (tags.ContainsKey("railway") && !TagIs(tags, "railway", "depot")))
                return null;
            var name = tags.TryGetValue("name", out var n) ? n : string.Empty;
            var op = tags.TryGetValue("operator", out var o) ? o : string.Empty;
            if (HasAny(name, SchoolWords) || HasAny(op, SchoolWords) || TagIs(tags, "amenity", "school"))
                return null;
            var depotTag = TagIs(tags, "industrial", "depot") || TagIs(tags, "amenity", "bus_depot") || TagIs(tags, "landuse", "depot") ||
                           TagIs(tags, "railway", "depot");
            var landTag = depotTag || TagIs(tags, "landuse", "industrial") || TagIs(tags, "landuse", "railway");
            if (!landTag)
                return null;
            var metroBase = Regex.IsMatch(name, @"\b(metro|transit|bus)\b.*\bbase\b", RegexOptions.IgnoreCase);
            var namedDepot = metroBase || HasAny(name, TransitDepotNameWords);
            var vehicleTag = TagIs(tags, "bus", "yes") || TagIs(tags, "tram", "yes") || TagIs(tags, "light_rail", "yes");
            var lineOperator = op.Length > 0 && lineOperators.Contains(op);
            if (!(namedDepot || (depotTag && (vehicleTag || lineOperator))))
                return null;
            if (TagIs(tags, "tram", "yes") || HasAny(name, TramDepotNameWords))
                return OsmServiceKind.TramDepot;
            // Light rail and subway facilities (light rail is imported as subway track).
            if (TagIs(tags, "light_rail", "yes") || TagIs(tags, "subway", "yes") || TagIs(tags, "landuse", "railway") ||
                TagIs(tags, "railway", "depot") || HasAny(name, LightRailDepotNameWords))
                return OsmServiceKind.SubwayYard;
            return OsmServiceKind.BusDepot;
        }

        /// <summary>Transit depots (TransitDepotKind) as service sites, for OsmImportSystem.Services to place the vanilla depot in.</summary>
        private static void ReadTransitDepots(XmlDocument xml, Dictionary<long, XmlElement> waysById, Func<long, float2?> position, OsmDocument document)
        {
            var operators = new HashSet<string>(document.TransitRoutes.Select(r => r.Operator).Where(x => x.Length > 0), StringComparer.OrdinalIgnoreCase);

            List<float2> Ring(List<long> ids)
            {
                var points = new List<float2>(ids.Count);
                foreach (var id in ids)
                    if (position(id) is float2 p && (points.Count == 0 || math.distancesq(points[points.Count - 1], p) > 0.01f))
                        points.Add(p);
                while (points.Count > 1 && math.distancesq(points[0], points[points.Count - 1]) <= 0.01f)
                    points.RemoveAt(points.Count - 1);
                if (points.Count < 3)
                    return null;
                if (ParkingGeometry.SignedArea(points) < 0f)
                    points.Reverse();
                return points;
            }

            var found = new List<string>();
            void Add(long id, OsmServiceKind kind, Dictionary<string, string> tags, List<float2> ring)
            {
                if (ring == null)
                    return;
                var area = new OsmServiceArea { Id = id, Kind = kind, Name = tags.TryGetValue("name", out var nm) ? nm : string.Empty, IsSite = true };
                area.Ring.AddRange(ring);
                document.ServiceAreas.Add(area);
                found.Add($"{kind} '{area.Name}'");
            }

            foreach (var pair in waysById)
            {
                var ids = ReadNodeRefs(pair.Value);
                if (ids.Count < 4 || ids[0] != ids[ids.Count - 1])
                    continue;
                var tags = ReadTags(pair.Value);
                if (TransitDepotKind(tags, operators) is OsmServiceKind kind)
                    Add(pair.Key, kind, tags, Ring(ids));
            }

            var relations = xml.SelectNodes("/osm/relation");
            if (relations != null)
            {
                foreach (XmlElement relation in relations)
                {
                    var tags = ReadTags(relation);
                    if (!TagIs(tags, "type", "multipolygon") || !(TransitDepotKind(tags, operators) is OsmServiceKind kind))
                        continue;
                    var outerParts = new List<List<long>>();
                    foreach (XmlElement member in relation.SelectNodes("member"))
                    {
                        if (member.GetAttribute("type") != "way" || member.GetAttribute("role") != "outer" ||
                            !long.TryParse(member.GetAttribute("ref"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var wayId) ||
                            !waysById.TryGetValue(wayId, out var way))
                            continue;
                        outerParts.Add(ReadNodeRefs(way));
                    }
                    // The largest outer ring: one depot per mapped depot.
                    var ring = AssembleRings(outerParts).Select(Ring).Where(r => r != null).OrderByDescending(r => ParkingGeometry.SignedArea(r)).FirstOrDefault();
                    Add(ReadLong(relation, "id"), kind, tags, ring);
                }
            }

            Mod.log.Info(found.Count > 0
                ? $"OSM transit depots: {found.Count} ({string.Join(", ", found)})."
                : "OSM transit depots: none mapped clearly enough; place depots by hand for the lines to get vehicles.");
        }

        internal static string TransitSummary(OsmDocument document)
        {
            int Count(OsmTransitMode mode, bool station) => document.TransitStops.Count(s => s.Mode == mode && s.IsStation == station);
            int Lines(OsmTransitMode mode) =>
                document.TransitRoutes.Where(r => r.Mode == mode).Select(r => r.MasterId != 0 ? r.MasterId : r.Id).Distinct().Count();
            return $"OSM public transport: {Count(OsmTransitMode.Bus, false)} bus stops, {Count(OsmTransitMode.Tram, false)} tram stops, " +
                   $"{Count(OsmTransitMode.Train, true)} train, {Count(OsmTransitMode.Tram, true)} tram and {Count(OsmTransitMode.Subway, true)} subway or light rail stations; " +
                   $"lines: {Lines(OsmTransitMode.Bus)} bus, {Lines(OsmTransitMode.Tram)} tram, {Lines(OsmTransitMode.Train)} train, {Lines(OsmTransitMode.Subway)} subway or light rail " +
                   $"({document.TransitRoutes.Count} directions)";
        }
    }
}
