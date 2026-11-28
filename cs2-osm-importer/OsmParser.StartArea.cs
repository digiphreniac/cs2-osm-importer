using System;
using System.Collections.Generic;
using System.Linq;
using Unity.Mathematics;

namespace cs2_osm_importer
{
    /// <summary>
    /// "Starting tiles only" and "ImportOnlyAreas": generation builds the map's starting tiles and, across the whole map, the roads that tie
    /// them to the map edge (highways with their ramps and railways, optionally primary arterials). Every other way is
    /// cut where it leaves the starting area, a dead end just inside it, and parks, parking lots and bridge trenches
    /// outside it are left out. The loaded document is not changed: generation works on a copy.
    /// </summary>
    internal static partial class OsmParser
    {
        // Ways cut at the starting area's edge end this far inside it.
        private const float StartAreaInsetMeters = 2f;

        private static readonly HashSet<string> StartAreaConnectionTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "motorway", "motorway_link", "trunk", "trunk_link", "rail", "light_rail", "subway",
        };

        private static readonly HashSet<string> StartAreaArterialTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "primary", "primary_link",
        };

        /// <summary>
        /// A copy of <paramref name="source"/> for generating only inside <paramref name="inside"/> (plus the connection
        /// roads). Ways that stay whole are shared with the source; cut ways are new objects.
        /// </summary>
        internal static OsmDocument CutToStartArea(OsmDocument source, Func<float2, bool> inside, bool keepArterials, out string summary, string label = "starting tiles only")
        {
            var doc = new OsmDocument
            {
                NodeCount = source.NodeCount,
                InferredLaneCount = source.InferredLaneCount,
                CenterLat = source.CenterLat,
                CenterLon = source.CenterLon,
                ElevationMeters = source.ElevationMeters,
                Min = source.Min,
                Max = source.Max,
                OriginOffset = source.OriginOffset,
                HasBounds = source.HasBounds,
            };
            foreach (var pair in source.SourceNodePositions)
                doc.SourceNodePositions[pair.Key] = pair.Value;

            int whole = 0, cut = 0, dropped = 0, connections = 0;
            foreach (var way in source.Ways)
            {
                var highway = way.Highway ?? string.Empty;
                if (StartAreaConnectionTypes.Contains(highway) || (keepArterials && StartAreaArterialTypes.Contains(highway)))
                {
                    doc.Ways.Add(way);
                    connections++;
                    continue;
                }
                var flags = way.Points.Select(p => inside(p.xz)).ToList();
                if (flags.All(f => f))
                {
                    doc.Ways.Add(way);
                    whole++;
                    continue;
                }
                if (!flags.Any(f => f))
                {
                    dropped++;
                    continue;
                }
                cut++;
                foreach (var piece in CutWay(way, flags, inside))
                    doc.Ways.Add(piece);
            }

            doc.ParkingAreas.AddRange(source.ParkingAreas.Where(a => inside(ParkingGeometry.Centroid(a.Ring))));
            doc.Parks.AddRange(source.Parks.Where(a => inside(ParkingGeometry.Centroid(a.Ring))));
            doc.Lakes.AddRange(source.Lakes);
            doc.WaterAreas.AddRange(source.WaterAreas);
            // Power lines and substations across the whole map, like the highways: they bring the power in from the edge.
            doc.PowerLines.AddRange(source.PowerLines);
            doc.Substations.AddRange(source.Substations);
            doc.Trenches.AddRange(source.Trenches.Where(t => inside(t.Center)));
            doc.ZoneAreas.AddRange(source.ZoneAreas);
            doc.ServiceAreas.AddRange(source.ServiceAreas.Where(a => inside(ParkingGeometry.Centroid(a.Ring))));
            // Stops inside only; lines whole, like the highways and railways they run on (placement skips stops it has
            // no road or track for).
            doc.TransitStops.AddRange(source.TransitStops.Where(s => inside(s.Position)));
            doc.TransitRoutes.AddRange(source.TransitRoutes);

            summary = $"{label}: {whole} ways inside kept, {cut} cut at the area's edge, {dropped} outside left out, " +
                      $"{connections} highway and railway ways{(keepArterials ? " and arterials" : string.Empty)} kept across the map; " +
                      $"{doc.Parks.Count} of {source.Parks.Count} parks, {doc.ParkingAreas.Count} of {source.ParkingAreas.Count} parking lots and {doc.ServiceAreas.Count} of {source.ServiceAreas.Count} public services inside";
            return doc;
        }

        /// <summary>The runs of a way inside the area, each ended just inside its edge (found by bisection).</summary>
        private static IEnumerable<OsmWay> CutWay(OsmWay way, List<bool> flags, Func<float2, bool> inside)
        {
            var aligned = way.TerrainHeights.Count == way.Points.Count;
            var nodesAligned = way.NodeIds.Count == way.Points.Count;

            // The point a little inside the edge on segment from (inside) a to (outside) b.
            (float3 P, float H) EdgePoint(int ia, int ib)
            {
                float lo = 0f, hi = 1f;
                var a = way.Points[ia].xz;
                var b = way.Points[ib].xz;
                for (var k = 0; k < 24; k++)
                {
                    var mid = (lo + hi) * 0.5f;
                    if (inside(math.lerp(a, b, mid)))
                        lo = mid;
                    else
                        hi = mid;
                }
                var length = math.distance(a, b);
                var t = length > 0f ? math.max(0f, lo - StartAreaInsetMeters / length) : 0f;
                var h = aligned ? math.lerp(way.TerrainHeights[ia], way.TerrainHeights[ib], t) : 0f;
                return (math.lerp(way.Points[ia], way.Points[ib], t), h);
            }

            var i = 0;
            while (i < way.Points.Count)
            {
                if (!flags[i])
                {
                    i++;
                    continue;
                }
                var start = i;
                while (i < way.Points.Count && flags[i])
                    i++;
                var end = i - 1;
                var piece = CopyWayTags(way);
                if (start > 0)
                {
                    var (p, h) = EdgePoint(start, start - 1);
                    piece.Points.Add(p);
                    if (aligned) piece.TerrainHeights.Add(h);
                    if (nodesAligned) piece.NodeIds.Add(0L);
                }
                for (var k = start; k <= end; k++)
                {
                    piece.Points.Add(way.Points[k]);
                    if (aligned) piece.TerrainHeights.Add(way.TerrainHeights[k]);
                    if (nodesAligned) piece.NodeIds.Add(way.NodeIds[k]);
                }
                if (end < way.Points.Count - 1)
                {
                    var (p, h) = EdgePoint(end, end + 1);
                    piece.Points.Add(p);
                    if (aligned) piece.TerrainHeights.Add(h);
                    if (nodesAligned) piece.NodeIds.Add(0L);
                }
                for (var k = piece.Points.Count - 1; k > 0; k--)
                    if (math.distancesq(piece.Points[k].xz, piece.Points[k - 1].xz) < 0.0001f)
                    {
                        piece.Points.RemoveAt(k);
                        if (aligned) piece.TerrainHeights.RemoveAt(k);
                        if (nodesAligned) piece.NodeIds.RemoveAt(k);
                    }
                if (piece.Points.Count < 2)
                    continue;
                var keys = new HashSet<(int, int)>(piece.Points.Select(p => PointKey(p.xz)));
                bool On(float3 p) => keys.Contains(PointKey(p.xz));
                piece.Crosswalks.AddRange(way.Crosswalks.Where(f => On(f.Position)));
                piece.JunctionCrossings.AddRange(way.JunctionCrossings.Where(f => On(f.Position)));
                piece.StopSigns.AddRange(way.StopSigns.Where(f => On(f.Position)));
                piece.TrafficLights.AddRange(way.TrafficLights.Where(f => On(f.Position)));
                piece.TurnRestrictions.AddRange(way.TurnRestrictions.Where(r => On(r.ViaPosition)));
                piece.TramStretches.AddRange(way.TramStretches.Where(s => inside(s.A) && inside(s.B)));
                yield return piece;
            }
        }
    }
}
