using System;
using System.Collections.Generic;
using System.Linq;
using Game.Common;
using Game.Prefabs;
using Game.Zones;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace cs2_osm_importer
{
    /// <summary>
    /// Finished office buildings on the zoned land of university and college campuses ("Zone university campuses").
    ///
    /// Zoned office land only fills when the game asks for offices, and in a new city it does not (office building
    /// demand is 0), so a campus zoned for offices stays empty. So the importer places the buildings itself: for each
    /// run of zoned campus cells along a street it picks a vanilla level-1 office building whose lot fits, the way the
    /// game's own ZoneSpawnSystem does (a creation and object definition at the lot's position and rotation), and
    /// queues it with the service buildings (they share the plan, queue and apply steps).
    /// </summary>
    public partial class OsmImportSystem
    {
        // Front positions of the zone columns that came from campus land (set when zoning).
        private List<float2> _campusFronts = new List<float2>();

        private bool CampusBuildingsWanted =>
            (_activeGenerateOptions?.ZoneCampuses ?? false) && (_activeGenerateOptions?.GenerateZoning ?? false) && _campusFronts.Count > 0;

        // The service step's second pass (campus buildings), armed once after zoning.
        private bool _campusPass, _campusArmed;

        /// <summary>After zoning: re-arms the service step to place the campus buildings. True once, when armed.</summary>
        private bool ArmCampusPass()
        {
            if (_campusArmed || !CampusBuildingsWanted)
                return false;
            _campusArmed = true;
            _campusPass = true;
            _serviceStep = ServiceStep.NotStarted;
            return true;
        }

        private const float CampusFrontMatchMeters = 1f;
        // Footprints overlap when they do by more than this (m): lots of neighbouring blocks may touch.
        private const float CampusOverlapShrink = 1f;

        private sealed class CampusPrefab
        {
            public Entity Prefab;
            public int2 Lot;
            public ZoneType Zone;
        }

        /// <summary>Vanilla level-1 office buildings: the prefab, its lot (cells) and the zone it grows on.</summary>
        private List<CampusPrefab> FindCampusPrefabs()
        {
            var result = new List<CampusPrefab>();
            var officeZones = new HashSet<ZoneType>();
            var zoneTypes = ZoneCells.ResolveZoneTypes(EntityManager, _prefabSystem);
            // Low-rise offices only: the high office zone's buildings are towers, which a campus does not have.
            if (zoneTypes.TryGetValue(OsmZoneKind.OfficeLow, out var lowZone))
                officeZones.Add(lowZone);
            if (officeZones.Count == 0)
                return result;
            using var query = EntityManager.CreateEntityQuery(
                ComponentType.ReadOnly<BuildingData>(), ComponentType.ReadOnly<SpawnableBuildingData>(),
                ComponentType.ReadOnly<BuildingSpawnGroupData>(), ComponentType.ReadOnly<PrefabData>());
            using var prefabs = query.ToEntityArray(Allocator.Temp);
            foreach (var p in prefabs)
            {
                if (EntityManager.GetComponentData<SpawnableBuildingData>(p).m_Level != 1)
                    continue;
                var zone = EntityManager.GetSharedComponent<BuildingSpawnGroupData>(p).m_ZoneType;
                if (!officeZones.Contains(zone))
                    continue;
                var lot = EntityManager.GetComponentData<BuildingData>(p).m_LotSize;
                if (lot.x < 1 || lot.y < 1)
                    continue;
                result.Add(new CampusPrefab { Prefab = p, Lot = lot, Zone = zone });
            }
            return result;
        }

        /// <summary>The offices that suit a mapped hall: no bigger than the hall (a little over), the biggest first; the smallest when none.</summary>
        private static List<(Entity Prefab, float2 Size)> CampusCandidates(OsmServiceArea hall, List<(Entity Prefab, float2 Size)> all)
        {
            var area = ParkingGeometry.SignedArea(hall.Ring);
            var suited = all.Where(c => c.Size.x * c.Size.y <= area * 1.3f).ToList();
            return suited.Count > 0 ? suited : new List<(Entity, float2)> { all.OrderBy(c => c.Size.x * c.Size.y).First() };
        }

        private static (int, int) CampusKey(float2 p) => ((int)math.floor(p.x / CampusFrontMatchMeters), (int)math.floor(p.y / CampusFrontMatchMeters));

        /// <summary>Plans an office building for each fitting run of zoned campus cells. Returns how many.</summary>
        private int PlanCampusBuildings(PlacementContext ctx, List<CampusPrefab> prefabs)
        {
            if (prefabs.Count == 0 || _campusFronts.Count == 0)
                return 0;
            var index = new Dictionary<(int, int), List<float2>>();
            foreach (var f in _campusFronts)
            {
                var key = CampusKey(f);
                if (!index.TryGetValue(key, out var list))
                    index[key] = list = new List<float2>(1);
                list.Add(f);
            }
            bool IsCampus(float2 p)
            {
                var (kx, kz) = CampusKey(p);
                for (var dx = -1; dx <= 1; dx++)
                    for (var dz = -1; dz <= 1; dz++)
                        if (index.TryGetValue((kx + dx, kz + dz), out var list))
                            foreach (var f in list)
                                if (math.distance(f, p) < CampusFrontMatchMeters)
                                    return true;
                return false;
            }

            var planned = 0;
            var order = prefabs.OrderByDescending(p => p.Lot.x * p.Lot.y).ToList();
            using var blocks = ZoneCells.QueryBlocks(EntityManager);
            foreach (var entity in blocks)
            {
                var block = EntityManager.GetComponentData<Block>(entity);
                var cells = EntityManager.GetBuffer<Cell>(entity, true);
                var campus = new bool[block.m_Size.x];
                var any = false;
                for (var x = 0; x < block.m_Size.x; x++)
                {
                    campus[x] = IsCampus(ZoneUtils.GetCellPosition(block, new int2(x, 0)).xz);
                    any |= campus[x];
                }
                if (!any)
                    continue;

                bool Free(int x, int y, ZoneType zone)
                {
                    var cell = cells[y * block.m_Size.x + x];
                    return (cell.m_State & CellFlags.Visible) != 0 && (cell.m_State & (CellFlags.Blocked | CellFlags.Occupied)) == 0 &&
                           cell.m_Zone.Equals(zone);
                }

                var used = new bool[block.m_Size.x];
                for (var x = 0; x < block.m_Size.x; x++)
                {
                    if (!campus[x] || used[x] || cells[x].m_Zone.Equals(ZoneType.None))
                        continue;
                    var zone = cells[x].m_Zone;
                    // Larger lots first, with some variety (the game's score has randomness too).
                    var seed = (uint)(math.hash(new float2(block.m_Position.x, block.m_Position.z)) ^ (uint)(x * 2654435761u)) | 1u;
                    var random = new Unity.Mathematics.Random(seed);
                    CampusPrefab chosen = null;
                    var best = float.MinValue;
                    foreach (var p in order)
                    {
                        if (!p.Zone.Equals(zone) || p.Lot.x > block.m_Size.x - x || p.Lot.y > block.m_Size.y)
                            continue;
                        var fits = true;
                        for (var cx = x; cx < x + p.Lot.x && fits; cx++)
                        {
                            if (!campus[cx] || used[cx])
                            {
                                fits = false;
                                break;
                            }
                            for (var cy = 0; cy < p.Lot.y; cy++)
                                if (!Free(cx, cy, zone))
                                {
                                    fits = false;
                                    break;
                                }
                        }
                        if (!fits)
                            continue;
                        var score = p.Lot.x * p.Lot.y * random.NextFloat(0.7f, 1f);
                        if (score > best)
                        {
                            best = score;
                            chosen = p;
                        }
                    }
                    if (chosen == null)
                        continue;

                    var position = ZoneUtils.GetPosition(block, new int2(x, 0), new int2(x + chosen.Lot.x, chosen.Lot.y));
                    var rotation = ZoneUtils.GetRotation(block);
                    var front = math.mul(rotation, new float3(0f, 0f, 1f)).xz;
                    var footprint = new Footprint
                    {
                        Center = position.xz,
                        Front = math.normalizesafe(front, new float2(0f, 1f)),
                        Width = chosen.Lot.x * 8f - CampusOverlapShrink,
                        Depth = chosen.Lot.y * 8f - CampusOverlapShrink,
                    };
                    if (ctx.Placed.Any(o => math.distancesq(o.Footprint.Center, footprint.Center) < 90000f && o.Footprint.Overlaps(footprint)))
                        continue;
                    for (var cx = x; cx < x + chosen.Lot.x; cx++)
                        used[cx] = true;
                    ctx.Placed.Add((footprint, Entity.Null));
                    ctx.Buildings.Add((chosen.Prefab, position, rotation, (int)(random.NextUInt() & 0x7fffffff)));
                    _campusPrefabsUsed.Add(chosen.Prefab);
                    planned++;
                }
            }
            return planned;
        }

        private readonly HashSet<Entity> _campusPrefabsUsed = new HashSet<Entity>();
    }
}
