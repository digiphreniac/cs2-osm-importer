using System.Collections.Generic;
using System.Linq;
using Game.Areas;
using Unity.Mathematics;

namespace cs2_osm_importer
{
    /// <summary>
    /// "Starting tiles only": the generation works on a copy of the loaded document cut to the map's starting tiles
    /// (OsmParser.CutToStartArea); the loaded document comes back when the generation completes.
    /// </summary>
    public partial class OsmImportSystem
    {
        private OsmDocument _loadedDocument;

        private void ApplyStartArea()
        {
            var tiles = World.GetOrCreateSystemManaged<MapTileSystem>().GetStartTiles();
            var polygons = new List<List<float2>>();
            foreach (var tile in tiles)
            {
                if (!EntityManager.Exists(tile) || !EntityManager.HasBuffer<Node>(tile))
                    continue;
                var nodes = EntityManager.GetBuffer<Node>(tile, true);
                var ring = new List<float2>(nodes.Length);
                foreach (var n in nodes)
                    ring.Add(n.m_Position.xz);
                if (ring.Count >= 3)
                    polygons.Add(ring);
            }
            if (polygons.Count == 0)
            {
                Mod.log.Warn("Starting tiles only: this map has no starting tiles set; generating the whole map.");
                return;
            }
            var lo = polygons.SelectMany(p => p).Aggregate(new float2(float.MaxValue), math.min);
            var hi = polygons.SelectMany(p => p).Aggregate(new float2(float.MinValue), math.max);
            bool Inside(float2 p) =>
                p.x >= lo.x && p.y >= lo.y && p.x <= hi.x && p.y <= hi.y && polygons.Any(poly => ParkingGeometry.Contains(poly, p));

            _loadedDocument = _document;
            _document = OsmParser.CutToStartArea(_loadedDocument, Inside, _activeGenerateOptions.KeepArterials, out var summary);
            Mod.log.Info($"Generation on {polygons.Count} starting tiles ({lo.x:F0},{lo.y:F0} to {hi.x:F0},{hi.y:F0}), {summary}.");
        }

        /// <summary>
        /// "ImportOnlyAreas": the same cut as the starting tiles, to the rectangles the options give (ZoneOnlyAreas' format).
        /// Roads outside them are not built (and end just inside their edge), so a city imported for one part of the map
        /// has no empty street grids around it; highways and railways still run across the whole map.
        /// </summary>
        private void ApplyImportAreas()
        {
            var areas = ParseZoneAreas(_activeGenerateOptions.ImportOnlyAreas, _document);
            if (areas == null)
            {
                Mod.log.Warn($"Import only areas: '{_activeGenerateOptions.ImportOnlyAreas}' has no usable area; generating the whole map.");
                return;
            }
            bool Inside(float2 p) => areas.Any(a => p.x >= a.Min.x && p.y >= a.Min.y && p.x <= a.Max.x && p.y <= a.Max.y);
            _loadedDocument = _document;
            _document = OsmParser.CutToStartArea(_loadedDocument, Inside, _activeGenerateOptions.KeepArterials, out var summary, "import only areas");
            Mod.log.Info($"Generation on {areas.Count} area(s) ({string.Join("; ", areas.Select(a => $"{a.Name} {a.Min.x:F0},{a.Min.y:F0} to {a.Max.x:F0},{a.Max.y:F0}"))}), {summary}.");
        }

        private void RestoreLoadedDocument()
        {
            if (_loadedDocument == null)
                return;
            _document = _loadedDocument;
            _loadedDocument = null;
        }
    }
}
