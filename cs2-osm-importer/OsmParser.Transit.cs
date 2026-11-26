using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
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
                case "light_rail":
                    return OsmTransitMode.Tram;
                case "train":
                    return OsmTransitMode.Train;
                case "subway":
                    return OsmTransitMode.Subway;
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
            if (TagIs(tags, "tram", "yes") || TagIs(tags, "light_rail", "yes"))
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
            if (TagIs(tags, "station", "subway") || TagIs(tags, "subway", "yes"))
                return OsmTransitMode.Subway;
            if (TagIs(tags, "station", "light_rail") || TagIs(tags, "light_rail", "yes") || TagIs(tags, "tram", "yes"))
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
        }

        internal static string TransitSummary(OsmDocument document)
        {
            int Count(OsmTransitMode mode, bool station) => document.TransitStops.Count(s => s.Mode == mode && s.IsStation == station);
            int Lines(OsmTransitMode mode) =>
                document.TransitRoutes.Where(r => r.Mode == mode).Select(r => r.MasterId != 0 ? r.MasterId : r.Id).Distinct().Count();
            return $"OSM public transport: {Count(OsmTransitMode.Bus, false)} bus stops, {Count(OsmTransitMode.Tram, false)} tram stops, " +
                   $"{Count(OsmTransitMode.Train, true)} train, {Count(OsmTransitMode.Tram, true)} light rail and {Count(OsmTransitMode.Subway, true)} subway stations; " +
                   $"lines: {Lines(OsmTransitMode.Bus)} bus, {Lines(OsmTransitMode.Tram)} tram, {Lines(OsmTransitMode.Train)} train, {Lines(OsmTransitMode.Subway)} subway " +
                   $"({document.TransitRoutes.Count} directions)";
        }
    }
}
