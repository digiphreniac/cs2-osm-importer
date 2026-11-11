using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Unity.Mathematics;

namespace cs2_osm_importer
{
    /// <summary>
    /// CS2 builds on a 14,336 m square (±7168 m around the map centre), and the game marks every network node at or
    /// beyond its edge as an outside connection (Game.Tools.GenerateNodesSystem: a node outside the terrain bounds gets
    /// Game.Net.OutsideConnection, and the road's prefab adds the outside connection marker to it). OSM extracts hold
    /// whole ways, so imported roads, paths and park walkways ran on past the edge (up to 5 km on full Seattle) and every
    /// node out there became an outside connection, mid-road and on park paths alike.
    ///
    /// Ways are clipped at the edge instead. Main roads (motorway to tertiary) and railways end just past it, so each
    /// becomes one outside connection where it leaves the map, as on the game's own maps; everything else ends just
    /// inside, a dead end at the edge. Parks and parking lots beyond the edge are left out.
    /// </summary>
    internal static partial class OsmParser
    {
        internal const float PlayableHalfSizeMeters = 7168f;
        // Main roads and railways end this far past the edge (one node outside the terrain: the outside connection)...
        private const float OutsideConnectionMeters = 2f;
        // ... other ways this far inside it. The game counts a node as outside from about 1 m inside the 7168 m line
        // (an alley ending at 7167 m became an outside connection), so the margin is wider than that.
        private const float EdgeInsetMeters = 10f;
        // A main road keeps no other point this close to the edge than its end: a second point 3 m before the end made a
        // second outside connection beside the first.
        private const float EdgeClearMeters = 10f;

        private static readonly HashSet<string> OutsideConnectionTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "motorway", "trunk", "primary", "secondary", "tertiary", "rail",
        };

        private static readonly PropertyInfo[] WayTagProperties =
            typeof(OsmWay).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite && p.CanRead).ToArray();

        private static OsmWay CopyWayTags(OsmWay way)
        {
            var copy = new OsmWay();
            foreach (var p in WayTagProperties)
                p.SetValue(copy, p.GetValue(way));
            return copy;
        }

        private static bool InsideSquare(float2 p, float half) => math.abs(p.x) <= half && math.abs(p.y) <= half;

        /// <summary>The part of segment a-b inside the square (Liang-Barsky), as parameters along it; false if none.</summary>
        private static bool ClipSegment(float2 a, float2 b, float half, out float t0, out float t1)
        {
            t0 = 0f;
            t1 = 1f;
            var d = b - a;
            float[] p = { -d.x, d.x, -d.y, d.y };
            float[] q = { a.x + half, half - a.x, a.y + half, half - a.y };
            for (var i = 0; i < 4; i++)
            {
                if (math.abs(p[i]) < 1e-9f)
                {
                    if (q[i] < 0f)
                        return false;
                    continue;
                }
                var r = q[i] / p[i];
                if (p[i] < 0f)
                    t0 = math.max(t0, r);
                else
                    t1 = math.min(t1, r);
                if (t0 > t1)
                    return false;
            }
            return true;
        }

        private static List<OsmWay> ClipToPlayableArea(List<OsmWay> ways, OsmDocument document)
        {
            var result = new List<OsmWay>(ways.Count);
            int clipped = 0, dropped = 0, connections = 0, pieces = 0;
            foreach (var way in ways)
            {
                if (way.Points.All(p => InsideSquare(p.xz, PlayableHalfSizeMeters)))
                {
                    result.Add(way);
                    continue;
                }
                var main = OutsideConnectionTypes.Contains(way.Highway ?? string.Empty);
                var half = main ? PlayableHalfSizeMeters + OutsideConnectionMeters : PlayableHalfSizeMeters - EdgeInsetMeters;
                var aligned = way.TerrainHeights.Count == way.Points.Count;
                var nodesAligned = way.NodeIds.Count == way.Points.Count;

                // Inside runs of the polyline, each a list of (point, terrain height, node id or 0).
                var runs = new List<List<(float3 P, float H, long Id)>>();
                List<(float3 P, float H, long Id)> run = null;
                for (var i = 1; i < way.Points.Count; i++)
                {
                    var a = way.Points[i - 1];
                    var b = way.Points[i];
                    if (!ClipSegment(a.xz, b.xz, half, out var t0, out var t1))
                    {
                        run = null;
                        continue;
                    }
                    var ha = aligned ? way.TerrainHeights[i - 1] : a.y;
                    var hb = aligned ? way.TerrainHeights[i] : b.y;
                    if (run == null)
                    {
                        run = new List<(float3, float, long)>();
                        runs.Add(run);
                        run.Add(t0 <= 0f ? (a, ha, nodesAligned ? way.NodeIds[i - 1] : 0L) : (math.lerp(a, b, t0), math.lerp(ha, hb, t0), 0L));
                    }
                    if (t1 >= 1f)
                    {
                        run.Add((b, hb, nodesAligned ? way.NodeIds[i] : 0L));
                    }
                    else
                    {
                        run.Add((math.lerp(a, b, t1), math.lerp(ha, hb, t1), 0L));
                        run = null;
                    }
                }

                clipped++;
                var first = true;
                foreach (var r in runs)
                {
                    // Drop consecutive duplicates and runs too short to build.
                    for (var i = r.Count - 1; i > 0; i--)
                        if (math.distancesq(r[i].P.xz, r[i - 1].P.xz) < 0.0001f)
                            r.RemoveAt(i);
                    if (main)
                        for (var i = r.Count - 2; i >= 1; i--)
                            if (!InsideSquare(r[i].P.xz, PlayableHalfSizeMeters - EdgeClearMeters))
                                r.RemoveAt(i);
                    if (r.Count < 2 || Enumerable.Range(1, r.Count - 1).Sum(i => math.distance(r[i].P.xz, r[i - 1].P.xz)) < 1f)
                        continue;
                    var piece = first ? way : CopyWayTags(way);
                    var keys = new HashSet<(int, int)>(r.Select(x => PointKey(x.P.xz)));
                    if (!first)
                    {
                        // Node features of the original way that sit on this piece move to it.
                        void Move(List<OsmRoadNodeFeature> from, List<OsmRoadNodeFeature> to)
                        {
                            foreach (var f in from.Where(f => keys.Contains(PointKey(f.Position.xz))).ToList())
                            {
                                from.Remove(f);
                                to.Add(f);
                            }
                        }
                        Move(way.Crosswalks, piece.Crosswalks);
                        Move(way.JunctionCrossings, piece.JunctionCrossings);
                        Move(way.StopSigns, piece.StopSigns);
                        Move(way.TrafficLights, piece.TrafficLights);
                    }
                    piece.Points.Clear();
                    piece.TerrainHeights.Clear();
                    piece.NodeIds.Clear();
                    foreach (var (p, h, id) in r)
                    {
                        piece.Points.Add(p);
                        if (aligned)
                            piece.TerrainHeights.Add(h);
                        if (nodesAligned)
                            piece.NodeIds.Add(id);
                    }
                    result.Add(piece);
                    pieces++;
                    if (main)
                        connections += new[] { r[0].P.xz, r[r.Count - 1].P.xz }.Count(p => !InsideSquare(p, PlayableHalfSizeMeters));
                    first = false;
                }
                if (first)
                {
                    dropped++;
                    continue;
                }
                // Features left beyond the edge go.
                foreach (var list in new[] { way.Crosswalks, way.JunctionCrossings, way.StopSigns, way.TrafficLights })
                    list.RemoveAll(f => !InsideSquare(f.Position.xz, PlayableHalfSizeMeters));
                way.TurnRestrictions.RemoveAll(t => !InsideSquare(t.ViaPosition.xz, PlayableHalfSizeMeters));
                way.TramStretches.RemoveAll(s => !InsideSquare(s.A, PlayableHalfSizeMeters) || !InsideSquare(s.B, PlayableHalfSizeMeters));
            }

            var parks = document.Parks.RemoveAll(a => !InsideSquare(ParkingGeometry.Centroid(a.Ring), PlayableHalfSizeMeters));
            var lots = document.ParkingAreas.RemoveAll(a => !InsideSquare(ParkingGeometry.Centroid(a.Ring), PlayableHalfSizeMeters));
            if (clipped > 0 || parks > 0 || lots > 0)
                Mod.log.Info($"Playable area: {clipped} ways ran past the {2 * PlayableHalfSizeMeters / 1000f:F1} km square and were clipped at its edge " +
                             $"({pieces} pieces kept, {dropped} ways entirely outside dropped; {connections} main road and railway ends left just past the edge " +
                             $"as outside connections); {parks} parks and {lots} parking lots outside left out.");
            return result;
        }
    }
}
