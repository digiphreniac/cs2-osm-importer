using System;
using System.Collections.Generic;
using System.Linq;
using Game.Common;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;
using ObjectTransform = Game.Objects.Transform;

namespace cs2_osm_importer
{
    /// <summary>
    /// A map's own trees stay where they are when an OSM heightmap is imported onto it, so many end up standing in the
    /// new lakes and the sea (83,776 of the Plains map's 201,166 on full Seattle). Generate deletes the map's unowned
    /// trees that stand inside an OSM water area (lakes, rivers, canals, reservoirs; islands kept) or on ground below the
    /// map's sea level. The importer's own park trees are left alone (they already keep off water). Deleted map trees
    /// do not come back with Delete Generated.
    /// </summary>
    public partial class OsmImportSystem
    {
        private enum MapTreeStep { NotStarted, Deleting, Done }

        private const int MapTreesPerFrame = 8192;
        private const float WaterAreaCell = 128f;

        private MapTreeStep _mapTreeStep = MapTreeStep.NotStarted;
        private readonly List<Entity> _mapTreesToDelete = new List<Entity>();
        private int _mapTreeIndex;

        private void ResetMapTreeState()
        {
            _mapTreeStep = MapTreeStep.NotStarted;
            _mapTreesToDelete.Clear();
            _mapTreeIndex = 0;
        }

        /// <summary>One step per call. True while the tree work needs more frames.</summary>
        private bool ProcessMapTreeStep()
        {
            try
            {
                switch (_mapTreeStep)
                {
                    case MapTreeStep.NotStarted:
                        _mapTreeStep = MapTreeStep.Done;
                        if (_document == null)
                            return false;
                        FindMapTreesInWater();
                        if (_mapTreesToDelete.Count == 0)
                            return false;
                        _mapTreeStep = MapTreeStep.Deleting;
                        return true;

                    case MapTreeStep.Deleting:
                        var end = Math.Min(_mapTreesToDelete.Count, _mapTreeIndex + MapTreesPerFrame);
                        var batch = new List<Entity>(end - _mapTreeIndex);
                        for (; _mapTreeIndex < end; _mapTreeIndex++)
                        {
                            var e = _mapTreesToDelete[_mapTreeIndex];
                            if (EntityManager.Exists(e) && !EntityManager.HasComponent<Deleted>(e))
                                batch.Add(e);
                        }
                        if (batch.Count > 0)
                        {
                            using var array = new NativeArray<Entity>(batch.ToArray(), Allocator.Temp);
                            EntityManager.AddComponent<Deleted>(array);
                            EntityManager.AddComponent<Updated>(array);
                        }
                        if (_mapTreeIndex >= _mapTreesToDelete.Count)
                        {
                            _mapTreeStep = MapTreeStep.Done;
                            _mapTreesToDelete.Clear();
                        }
                        return true;

                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                Mod.log.Error(ex);
                _mapTreeStep = MapTreeStep.Done;
                return false;
            }
        }

        private void FindMapTreesInWater()
        {
            // Water areas on a grid by bounding box.
            var grid = new Dictionary<(int, int), List<OsmLake>>();
            foreach (var w in _document.WaterAreas)
            {
                var b = ParkingGeometry.Bounds(w.Ring);
                for (var x = (int)math.floor(b.x / WaterAreaCell); x <= (int)math.floor(b.z / WaterAreaCell); x++)
                for (var z = (int)math.floor(b.y / WaterAreaCell); z <= (int)math.floor(b.w / WaterAreaCell); z++)
                {
                    if (!grid.TryGetValue((x, z), out var list))
                        grid[(x, z)] = list = new List<OsmLake>();
                    list.Add(w);
                }
            }

            bool InWaterArea(float2 p)
            {
                if (!grid.TryGetValue(((int)math.floor(p.x / WaterAreaCell), (int)math.floor(p.y / WaterAreaCell)), out var list))
                    return false;
                foreach (var w in list)
                    if (ParkingGeometry.Contains(w.Ring, p) && !w.Holes.Any(h => ParkingGeometry.Contains(h, p)))
                        return true;
                return false;
            }

            var sea = MapSeaLevel;
            var importerTrees = new HashSet<Entity>(_generatedParkEntities);
            int trees = 0, inArea = 0, belowSea = 0;
            foreach (var e in QueryEntities(ComponentType.ReadOnly<Game.Objects.Tree>(), ComponentType.ReadOnly<ObjectTransform>()))
            {
                if (EntityManager.HasComponent<Owner>(e) || EntityManager.HasComponent<Deleted>(e) || importerTrees.Contains(e))
                    continue;
                trees++;
                var p = EntityManager.GetComponentData<ObjectTransform>(e).m_Position;
                if (InWaterArea(p.xz))
                    inArea++;
                else if (sea > 0f && SampleTerrainHeight(new float3(p.x, 0f, p.z)) < sea)
                    belowSea++;
                else
                    continue;
                _mapTreesToDelete.Add(e);
            }
            Mod.log.Info($"Map trees: {_mapTreesToDelete.Count} of the map's {trees} trees stand in water and are removed " +
                         $"({inArea} inside {_document.WaterAreas.Count} OSM water areas, {belowSea} on ground below the {sea:F1} m sea level).");
        }
    }
}
