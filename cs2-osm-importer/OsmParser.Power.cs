using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using Unity.Mathematics;

namespace cs2_osm_importer
{
    /// <summary>
    /// OSM transmission lines (power=line, power=cable) and substations, for OsmImportSystem.Utilities. On full Seattle
    /// these are well mapped (84 km of 115 and 230 kV line, 24 substations), unlike the distribution network
    /// (power=minor_line), which is left out: CS2's streets carry the low voltage themselves.
    ///
    /// Lines are clipped at the map edge like the main roads: a line leaving the map ends just past the edge, where the
    /// game makes it an electricity outside connection (the city imports power there, as Seattle does from its dams).
    /// </summary>
    internal static partial class OsmParser
    {
        // A substation mapped as a point gets a square outline this wide.
        private const float SubstationPointSize = 30f;

        private static void ReadPower(XmlDocument xml, XmlNodeList wayElements, Dictionary<long, GeoNode> nodes, HashSet<long> roadNodeIds,
            OsmDocument document, OsmImportOptions options)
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
                    if (Position(id) is float2 p && (points.Count == 0 || math.distancesq(points[points.Count - 1], p) > 0.01f))
                        points.Add(p);
                while (points.Count > 1 && math.distancesq(points[0], points[points.Count - 1]) <= 0.01f)
                    points.RemoveAt(points.Count - 1);
                if (points.Count < 3)
                    return null;
                if (ParkingGeometry.SignedArea(points) < 0f)
                    points.Reverse();
                return points;
            }

            void AddSubstation(long id, Dictionary<string, string> tags, List<float2> ring, bool isPoint)
            {
                if (ring == null)
                    return;
                var s = new OsmSubstation { Id = id, Name = tags.TryGetValue("name", out var n) ? n : string.Empty, IsPoint = isPoint };
                s.Ring.AddRange(ring);
                document.Substations.Add(s);
            }

            var lines = new List<OsmPowerLine>();
            foreach (XmlElement wayElement in wayElements)
            {
                var tags = ReadTags(wayElement);
                if (!tags.TryGetValue("power", out var power))
                    continue;
                var ids = ReadNodeRefs(wayElement);
                var id = ReadLong(wayElement, "id");
                if (power == "line" || power == "cable")
                {
                    var line = new OsmPowerLine { Id = id, Cable = power == "cable", VoltageKv = VoltageKv(tags) };
                    foreach (var nodeId in ids)
                    {
                        if (!(Position(nodeId) is float2 p))
                            continue;
                        if (line.Points.Count > 0 && math.distancesq(line.Points[line.Points.Count - 1], p) < 0.01f)
                            continue;
                        line.Points.Add(p);
                        line.NodeIds.Add(nodeId);
                    }
                    if (line.Points.Count >= 2)
                        lines.Add(line);
                }
                else if (power == "substation" && ids.Count >= 4 && ids[0] == ids[ids.Count - 1])
                    AddSubstation(id, tags, Ring(ids), false);
            }

            var relations = xml.SelectNodes("/osm/relation");
            if (relations != null)
            {
                Dictionary<long, XmlElement> wayById = null;
                foreach (XmlElement relation in relations)
                {
                    var tags = ReadTags(relation);
                    if (!tags.TryGetValue("power", out var power) || power != "substation" || !tags.TryGetValue("type", out var type) || type != "multipolygon")
                        continue;
                    if (wayById == null)
                    {
                        wayById = new Dictionary<long, XmlElement>();
                        foreach (XmlElement w in wayElements)
                            wayById[ReadLong(w, "id")] = w;
                    }
                    var outer = new List<List<long>>();
                    foreach (XmlElement member in relation.SelectNodes("member"))
                        if (member.GetAttribute("type") == "way" && member.GetAttribute("role") != "inner" && wayById.TryGetValue(ReadLong(member, "ref"), out var w))
                            outer.Add(ReadNodeRefs(w));
                    foreach (var ring in AssembleRings(outer))
                        AddSubstation(ReadLong(relation, "id"), tags, Ring(ring), false);
                }
            }

            // Substations mapped as points, unless inside one mapped as an area.
            var half = SubstationPointSize * 0.5f;
            foreach (var pair in nodes)
            {
                var t = pair.Value.Tags;
                if (ReferenceEquals(t, GeoNode.NoTags) || !t.TryGetValue("power", out var power) || power != "substation")
                    continue;
                if (!(Position(pair.Key) is float2 p) || document.Substations.Any(s => !s.IsPoint && ParkingGeometry.Contains(s.Ring, p)))
                    continue;
                AddSubstation(pair.Key, t, new List<float2> { p + new float2(-half, -half), p + new float2(half, -half), p + new float2(half, half), p + new float2(-half, half) }, true);
            }

            var before = lines.Count;
            var pieces = ClipPowerLines(lines, out var connections);
            document.Substations.RemoveAll(s => !InsideTerrain(ParkingGeometry.Centroid(s.Ring), -EdgeInsetMeters));
            var tidy = TidyPowerLines(pieces, document.Substations, out var snapped, out var trimmedMeters, out var freeEnds);
            document.PowerLines.AddRange(tidy);
            Mod.log.Info($"Power: {before} transmission lines read ({lines.Count(l => !l.Cable)} overhead, {lines.Count(l => l.Cable)} cables, " +
                         $"{lines.Sum(l => Length(l.Points)) / 1000f:F1} km), {pieces.Count} pieces inside the map with {connections} ends at its edge; " +
                         $"{snapped} line ends joined to a line {PowerSnapMeters:F0} m or less away, {trimmedMeters / 1000f:F1} km of dead-end line dropped, " +
                         $"{document.PowerLines.Count} pieces left with {freeEnds} free ends away from substations; {document.Substations.Count} substations.");
        }

        // A line end this close to a substation's outline belongs to it (the utilities step joins it to the transformer).
        internal const float SubstationReachMeters = 30f;

        // A line end with no line of its own kind joined to it, but one this close, is joined to that line.
        private const float PowerSnapMeters = 30f;

        private static (int X, int Y) PowerKey(float2 p) => ((int)math.round(p.x * 20f), (int)math.round(p.y * 20f));

        /// <summary>
        /// Every free end of a line makes the game raise "Powerline Not Connected" unless it is at a substation or the map
        /// edge. The OSM data leaves some ends a few metres short of the line they belong to: those are joined to it.
        /// The rest are real dead ends (a branch whose continuation is not mapped, or an isolated piece): they are cut
        /// back to the last point where lines meet, or to nothing, as they carry no power to anything.
        /// </summary>
        private static List<OsmPowerLine> TidyPowerLines(List<OsmPowerLine> pieces, List<OsmSubstation> substations, out int snapped, out float trimmedMeters, out int freeEnds)
        {
            snapped = 0;
            freeEnds = 0;
            trimmedMeters = 0f;

            bool AtTerminal(float2 p) =>
                !InsideTerrain(p, 0f) ||
                substations.Any(s => ParkingGeometry.Contains(s.Ring, p) || ParkingGeometry.DistanceToRing(s.Ring, p) <= SubstationReachMeters);

            // Segments meeting at each point, over every piece.
            var degree = new Dictionary<(int, int), int>();
            void Add((int, int) key, int n) => degree[key] = (degree.TryGetValue(key, out var d) ? d : 0) + n;
            foreach (var piece in pieces)
                for (var i = 1; i < piece.Points.Count; i++)
                {
                    Add(PowerKey(piece.Points[i - 1]), 1);
                    Add(PowerKey(piece.Points[i]), 1);
                }

            // Join free ends to a point of another line of the same kind within reach.
            foreach (var piece in pieces)
            {
                for (var side = 0; side < 2; side++)
                {
                    var end = side == 0 ? piece.Points[0] : piece.Points[piece.Points.Count - 1];
                    if (degree[PowerKey(end)] != 1 || AtTerminal(end))
                        continue;
                    var best = PowerSnapMeters;
                    var target = default(float2);
                    var found = false;
                    foreach (var other in pieces)
                    {
                        if (other == piece || other.Cable != piece.Cable)
                            continue;
                        foreach (var p in other.Points)
                        {
                            var d = math.distance(p, end);
                            if (d < best)
                            {
                                best = d;
                                target = p;
                                found = true;
                            }
                        }
                    }
                    if (!found)
                        continue;
                    if (side == 0)
                    {
                        piece.Points.Insert(0, target);
                        piece.NodeIds.Insert(0, 0L);
                    }
                    else
                    {
                        piece.Points.Add(target);
                        piece.NodeIds.Add(0L);
                    }
                    Add(PowerKey(end), 1);
                    Add(PowerKey(target), 1);
                    snapped++;
                }
            }

            // Cut dead ends back to where lines meet.
            // A piece cut back can leave the end of the piece it met free, one already looked at: repeat until nothing changes.
            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var piece in pieces)
                {
                    for (var side = 0; side < 2 && piece.Points.Count >= 2; side++)
                    {
                        while (piece.Points.Count >= 2)
                        {
                            var index = side == 0 ? 0 : piece.Points.Count - 1;
                            var next = side == 0 ? 1 : piece.Points.Count - 2;
                            var key = PowerKey(piece.Points[index]);
                            if (degree[key] != 1 || AtTerminal(piece.Points[index]))
                                break;
                            trimmedMeters += math.distance(piece.Points[index], piece.Points[next]);
                            degree[key]--;
                            degree[PowerKey(piece.Points[next])]--;
                            piece.Points.RemoveAt(index);
                            piece.NodeIds.RemoveAt(index);
                            changed = true;
                        }
                    }
                }
            }
            var left = pieces.Where(p => p.Points.Count >= 2).ToList();
            freeEnds = left.Sum(p => new[] { p.Points[0], p.Points[p.Points.Count - 1] }.Count(e => degree[PowerKey(e)] == 1 && !AtTerminal(e)));
            return left;
        }

        private static float Length(List<float2> points)
        {
            var length = 0f;
            for (var i = 1; i < points.Count; i++)
                length += math.distance(points[i - 1], points[i]);
            return length;
        }

        /// <summary>The highest voltage in a voltage tag ("115000;230000"), in kV; 0 when unknown.</summary>
        private static int VoltageKv(Dictionary<string, string> tags)
        {
            if (!tags.TryGetValue("voltage", out var v) || string.IsNullOrEmpty(v))
                return 0;
            var best = 0;
            foreach (var part in v.Split(';'))
                if (int.TryParse(part.Trim(), out var volts))
                    best = Math.Max(best, volts / 1000);
            return best;
        }

        /// <summary>
        /// Lines cut at the map edge like the main roads (OsmParser.PlayableArea): each piece inside ends just past the
        /// edge where it leaves the map, with no other point in the edge's clear zone.
        /// </summary>
        private static List<OsmPowerLine> ClipPowerLines(List<OsmPowerLine> lines, out int connections)
        {
            connections = 0;
            var result = new List<OsmPowerLine>();
            foreach (var line in lines)
            {
                if (line.Points.All(p => InsideTerrain(p, -EdgeTriggerMeters)))
                {
                    result.Add(line);
                    continue;
                }
                var runs = new List<List<(float2 P, long Id)>>();
                List<(float2 P, long Id)> run = null;
                for (var i = 1; i < line.Points.Count; i++)
                {
                    var a = line.Points[i - 1];
                    var b = line.Points[i];
                    if (!ClipSegment(a, b, OutsideConnectionMeters, out var t0, out var t1))
                    {
                        run = null;
                        continue;
                    }
                    if (run == null)
                    {
                        run = new List<(float2, long)>();
                        runs.Add(run);
                        run.Add(t0 <= 0f ? (a, line.NodeIds[i - 1]) : (math.lerp(a, b, t0), 0L));
                    }
                    if (t1 >= 1f)
                        run.Add((b, line.NodeIds[i]));
                    else
                    {
                        run.Add((math.lerp(a, b, t1), 0L));
                        run = null;
                    }
                }
                foreach (var r in runs)
                {
                    for (var i = r.Count - 1; i > 0; i--)
                        if (math.distancesq(r[i].P, r[i - 1].P) < 0.0001f)
                            r.RemoveAt(i);
                    for (var i = r.Count - 2; i >= 1; i--)
                        if (!InsideTerrain(r[i].P, -EdgeClearMeters))
                            r.RemoveAt(i);
                    if (r.Count < 2 || Length(r.Select(x => x.P).ToList()) < 1f)
                        continue;
                    var piece = new OsmPowerLine { Id = line.Id, Cable = line.Cable, VoltageKv = line.VoltageKv };
                    foreach (var (p, id) in r)
                    {
                        piece.Points.Add(p);
                        piece.NodeIds.Add(id);
                    }
                    result.Add(piece);
                    connections += new[] { r[0].P, r[r.Count - 1].P }.Count(p => !InsideTerrain(p, 0f));
                }
            }
            return result;
        }
    }
}
