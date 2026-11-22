using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Unity.Mathematics;

namespace cs2_osm_importer
{
    /// <summary>
    /// CS2 builds on a 14,336 m square around the map centre, and the game marks every network node at or beyond its
    /// edge as an outside connection (Game.Tools.GenerateNodesSystem: a node outside the terrain bounds, shrunk 0.1 m,
    /// gets Game.Net.OutsideConnection, and the road's prefab adds the outside connection marker to it). The bounds are
    /// not centred: TerrainUtils.GetBounds runs from -7168 m to (resolution - 1) / scale - 7168 = 7164.5 m in x and z,
    /// because the 4096-pixel heightmap's last pixel sits 3.5 m short of the far side. OSM extracts hold
    /// whole ways, so imported roads, paths and park walkways ran on past the edge (up to 5 km on full Seattle) and every
    /// node out there became an outside connection, mid-road and on park paths alike.
    ///
    /// Ways are clipped at the edge instead. Main roads (motorway to tertiary) and railways end just past it, so each
    /// becomes one outside connection where it leaves the map, as on the game's own maps; everything else ends just
    /// inside, a dead end at the edge. Parks and parking lots beyond the edge are left out, and parking lots that cross it
    /// are cut back inside, since their aisles are paths built from the outline.
    /// </summary>
    internal static partial class OsmParser
    {
        internal const float PlayableHalfSizeMeters = 7168f;
        // Main roads and railways end this far past the edge (one node outside the terrain: the outside connection)...
        private const float OutsideConnectionMeters = 2f;
        // ... other ways this far inside it.
        private const float EdgeInsetMeters = 10f;
        // A way is clipped when any point comes this close to the edge (closer than that may already count as outside).
        private const float EdgeTriggerMeters = 2f;
        // Parking lots cut back inside the edge smaller than this are left out.
        private const float MinTrimmedLotSquareMeters = 50f;
        // The game's terrain bounds in x and z (see above): a node outside them is an outside connection.
        private const float TerrainMinMeters = -PlayableHalfSizeMeters;
        private const float TerrainMaxMeters = PlayableHalfSizeMeters - 3.5f;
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

        /// <summary>A latitude and longitude as world x and z, by the projection every OSM node gets (see Project).</summary>
        internal static float2 ProjectToWorld(OsmDocument document, double latitude, double longitude)
        {
            var x = EarthRadiusMeters * (DegreesToRadians(longitude) - DegreesToRadians(document.CenterLon)) * Math.Cos(DegreesToRadians(document.CenterLat));
            var y = EarthRadiusMeters * (DegreesToRadians(latitude) - DegreesToRadians(document.CenterLat));
            return new float2((float)x, (float)y);
        }

        /// <summary>
        /// Zone cells this close to the playable edge, or beyond it, are skipped (see OsmGenerateOptions.ZoneEdgeInsetMeters).
        /// </summary>
        internal static bool InsidePlayableArea(float2 p, float inset) =>
            p.x >= TerrainMinMeters + inset && p.y >= TerrainMinMeters + inset && p.x <= TerrainMaxMeters - inset && p.y <= TerrainMaxMeters - inset;

        /// <summary>Inside the terrain bounds grown by <paramref name="grow"/> metres (shrunk when negative).</summary>
        private static bool InsideTerrain(float2 p, float grow) =>
            p.x >= TerrainMinMeters - grow && p.y >= TerrainMinMeters - grow && p.x <= TerrainMaxMeters + grow && p.y <= TerrainMaxMeters + grow;

        /// <summary>The part of segment a-b inside the terrain bounds grown by <paramref name="grow"/> (Liang-Barsky), as parameters along it; false if none.</summary>
        private static bool ClipSegment(float2 a, float2 b, float grow, out float t0, out float t1)
        {
            t0 = 0f;
            t1 = 1f;
            var d = b - a;
            float lo = TerrainMinMeters - grow, hi = TerrainMaxMeters + grow;
            float[] p = { -d.x, d.x, -d.y, d.y };
            float[] q = { a.x - lo, hi - a.x, a.y - lo, hi - a.y };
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
                if (way.Points.All(p => InsideTerrain(p.xz, -EdgeTriggerMeters)))
                {
                    result.Add(way);
                    continue;
                }
                var main = OutsideConnectionTypes.Contains(way.Highway ?? string.Empty);
                var grow = main ? OutsideConnectionMeters : -EdgeInsetMeters;
                var aligned = way.TerrainHeights.Count == way.Points.Count;
                var nodesAligned = way.NodeIds.Count == way.Points.Count;

                // Inside runs of the polyline, each a list of (point, terrain height, node id or 0).
                var runs = new List<List<(float3 P, float H, long Id)>>();
                List<(float3 P, float H, long Id)> run = null;
                for (var i = 1; i < way.Points.Count; i++)
                {
                    var a = way.Points[i - 1];
                    var b = way.Points[i];
                    if (!ClipSegment(a.xz, b.xz, grow, out var t0, out var t1))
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
                            if (!InsideTerrain(r[i].P.xz, -EdgeClearMeters))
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
                        connections += new[] { r[0].P.xz, r[r.Count - 1].P.xz }.Count(p => !InsideTerrain(p, 0f));
                    first = false;
                }
                if (first)
                {
                    dropped++;
                    continue;
                }
                // Features left beyond the edge go.
                foreach (var list in new[] { way.Crosswalks, way.JunctionCrossings, way.StopSigns, way.TrafficLights })
                    list.RemoveAll(f => !InsideTerrain(f.Position.xz, 0f));
                way.TurnRestrictions.RemoveAll(t => !InsideTerrain(t.ViaPosition.xz, 0f));
                way.TramStretches.RemoveAll(s => !InsideTerrain(s.A, 0f) || !InsideTerrain(s.B, 0f));
            }

            var parks = document.Parks.RemoveAll(a => !InsideTerrain(ParkingGeometry.Centroid(a.Ring), 0f));
            var lots = document.ParkingAreas.RemoveAll(a => !InsideTerrain(ParkingGeometry.Centroid(a.Ring), 0f));
            document.ServiceAreas.RemoveAll(a => !InsideTerrain(ParkingGeometry.Centroid(a.Ring), -EdgeInsetMeters));
            // A lot's aisles are paths planned inside its outline, so a lot reaching the edge is cut back inside it.
            var trimmed = 0;
            lots += document.ParkingAreas.RemoveAll(a =>
            {
                if (a.Ring.All(p => InsideTerrain(p, -EdgeTriggerMeters)))
                    return false;
                trimmed++;
                var ring = ClipRingToTerrain(a.Ring, -EdgeInsetMeters);
                a.Ring.Clear();
                a.Ring.AddRange(ring);
                return ring.Count < 3 || math.abs(ParkingGeometry.SignedArea(ring)) < MinTrimmedLotSquareMeters;
            });
            if (clipped > 0 || parks > 0 || lots > 0 || trimmed > 0)
                Mod.log.Info($"Playable area: {clipped} ways ran past the {2 * PlayableHalfSizeMeters / 1000f:F1} km square and were clipped at its edge " +
                             $"({pieces} pieces kept, {dropped} ways entirely outside dropped; {connections} main road and railway ends left just past the edge " +
                             $"as outside connections); {parks} parks and {lots} parking lots outside left out; {trimmed} parking lots cut back at the edge.");
            return result;
        }

        /// <summary>The ring cut to the terrain bounds grown by <paramref name="grow"/> (Sutherland-Hodgman); keeps its winding.</summary>
        private static List<float2> ClipRingToTerrain(List<float2> ring, float grow)
        {
            float lo = TerrainMinMeters - grow, hi = TerrainMaxMeters + grow;
            var output = new List<float2>(ring);
            for (var side = 0; side < 4 && output.Count > 0; side++)
            {
                var axis = side / 2;
                var keepAbove = side % 2 == 0;
                var limit = keepAbove ? lo : hi;
                bool In(float2 p) => keepAbove ? p[axis] >= limit : p[axis] <= limit;
                var input = output;
                output = new List<float2>(input.Count + 2);
                for (var i = 0; i < input.Count; i++)
                {
                    var cur = input[i];
                    var prev = input[(i + input.Count - 1) % input.Count];
                    if (In(cur) != In(prev))
                        output.Add(math.lerp(prev, cur, (limit - prev[axis]) / (cur[axis] - prev[axis])));
                    if (In(cur))
                        output.Add(cur);
                }
            }
            for (var i = output.Count - 1; i > 0; i--)
                if (math.distancesq(output[i], output[i - 1]) < 0.0001f)
                    output.RemoveAt(i);
            if (output.Count > 1 && math.distancesq(output[0], output[output.Count - 1]) < 0.0001f)
                output.RemoveAt(output.Count - 1);
            return output;
        }
    }
}
