using System;
using System.Collections.Generic;
using System.Linq;
using Game.Common;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;
using ObjectTransform = Game.Objects.Transform;

namespace cs2_osm_importer
{
    /// <summary>
    /// Essential services where OSM maps none (the generate option GenerateEssentials): water towers, sewage treatment
    /// plants, landfills, cemeteries, police and fire stations and clinics, for the housing the zoning just made room for.
    ///
    /// OSM maps few of these (full Seattle: 7 water towers and pump stations, no landfill, one cemetery), and a city of
    /// any size starts with failing water, sewage and garbage without them. So each stretch of zoned housing gets some,
    /// by an estimate of the citizens it can hold (ResidentialCitizensPerColumn) and a rule of thumb for what one
    /// building serves. The water tower (WaterTower01: 30,000 units, no water source needed) is the water supply
    /// because the pumping station draws surface water and delivers nothing away from a shore.
    ///
    /// They are placed by the same rules as the utility buildings from OSM (OsmImportSystem.Services): street front, a
    /// usable entrance, nothing in the way, within a few tens of metres of the wanted spot, searching outwards from it.
    /// A building that fits nowhere within the search distance is left out, with a log line.
    /// </summary>
    public partial class OsmImportSystem
    {
        private enum EssentialStep { NotStarted, Settling, Queueing, WaitingForApply, Done }

        private const int EssentialBuildingsPerFrame = 16;
        // The housing is grouped in cells this wide for water towers and for the larger services.
        private const float EssentialTowerCellMeters = 600f;
        private const float EssentialPlantCellMeters = 2000f;
        // Citizens one building serves (a rule of thumb from playing full Seattle: one tower's 30,000 units, a plant's
        // 400,000 units, a landfill, a cemetery...).
        private const float CitizensPerWaterTower = 2000f;
        private const float CitizensPerSewagePlant = 15000f;
        private const float CitizensPerLandfill = 8000f;
        private const float CitizensPerCemetery = 6000f;
        private const float CitizensPerPoliceStation = 4000f;
        private const float CitizensPerFireStation = 4000f;
        private const float CitizensPerClinic = 3000f;
        // Smaller groups than this get nothing of their own.
        private const float EssentialMinCitizens = 400f;
        // How far from the wanted spot to look for room (metres), and the size of the grounds tried at each spot.
        private const float EssentialSearchMeters = 700f;
        private const float EssentialRingHalfMeters = 60f;
        // Spots must lie this much further inside the playable edge than their grounds' half width.
        private const float EssentialEdgeMarginMeters = 60f;

        private EssentialStep _essentialStep = EssentialStep.NotStarted;
        private int _essentialWaitFrames, _essentialSettleFrames, _essentialQueueIndex;
        private PlacementContext _essentialPlan;
        private readonly List<Entity> _essentialDefinitions = new List<Entity>();
        private readonly HashSet<Entity> _essentialPrefabs = new HashSet<Entity>();
        private HashSet<Entity> _essentialBaseline = new HashSet<Entity>();
        private int _queuedEssentials;

        private void ResetEssentialState()
        {
            _essentialStep = EssentialStep.NotStarted;
            _essentialWaitFrames = 0;
            _essentialSettleFrames = 0;
            _essentialDefinitions.Clear();
            _essentialPlan = null;
        }

        private static float ResidentialCitizensPerColumn(OsmZoneKind kind)
        {
            switch (kind)
            {
                case OsmZoneKind.ResidentialLow: return 2.5f;
                case OsmZoneKind.ResidentialRow: return 4f;
                case OsmZoneKind.ResidentialMedium: return 8f;
                case OsmZoneKind.ResidentialHigh: return 20f;
                case OsmZoneKind.ResidentialMixed: return 10f;
                default: return 0f;
            }
        }

        /// <summary>One step per call. True while the essential services need more frames.</summary>
        private bool ProcessEssentialsStep()
        {
            try
            {
                switch (_essentialStep)
                {
                    case EssentialStep.NotStarted:
                        _essentialStep = EssentialStep.Done;
                        if (!(_activeGenerateOptions?.GenerateEssentials ?? false) || !_activeGenerateOptions.GenerateZoning || _zonedColumns == null || _zonedColumns.Count == 0)
                            return false;
                        SetStatus(L("OsmImporter.Status.Essentials", "Placing water, sewage and other essential services..."));
                        _essentialPlan = PlanEssentials();
                        if (_essentialPlan == null || _essentialPlan.Buildings.Count == 0)
                            return false;
                        ApplyPlannedDeletes(_essentialPlan);
                        _essentialStep = EssentialStep.Settling;
                        _essentialWaitFrames = 0;
                        _essentialQueueIndex = 0;
                        return true;

                    case EssentialStep.Settling:
                        if (++_essentialWaitFrames < ServiceDeleteSettleFrames)
                            return true;
                        _essentialStep = EssentialStep.Queueing;
                        return true;

                    case EssentialStep.Queueing:
                        _essentialQueueIndex = QueuePlannedBuildings(_essentialPlan, _essentialQueueIndex, EssentialBuildingsPerFrame, _essentialDefinitions);
                        if (_essentialQueueIndex < _essentialPlan.Buildings.Count)
                            return true;
                        _essentialPlan = null;
                        _essentialStep = EssentialStep.WaitingForApply;
                        _essentialWaitFrames = 0;
                        _essentialSettleFrames = 0;
                        return true;

                    case EssentialStep.WaitingForApply:
                        _essentialWaitFrames++;
                        if (!DefinitionsApplied(_essentialDefinitions, ref _essentialSettleFrames) && _essentialWaitFrames < MaxApplyWaitFrames)
                            return true;
                        var built = 0;
                        foreach (var p in _essentialPrefabs)
                            foreach (var e in QueryEntitiesWithPrefab(p, ComponentType.ReadOnly<ObjectTransform>()))
                                if (!_essentialBaseline.Contains(e) && !EntityManager.HasComponent<Owner>(e))
                                {
                                    _generatedServiceEntities.Add(e);
                                    built++;
                                }
                        HasGeneratedAssets |= built > 0;
                        Mod.log.Info($"Essentials built: {built}/{_queuedEssentials} buildings (after {_essentialWaitFrames} frames); " +
                                     $"{DestroyProcessedDefinitions(_essentialDefinitions)} processed definitions cleared.");
                        _essentialStep = EssentialStep.Done;
                        _postStepSettle = true;
                        return true;

                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                Mod.log.Error(ex);
                _essentialStep = EssentialStep.Done;
                return false;
            }
        }

        /// <summary>One group of housing: a cell's estimated citizens and where they are.</summary>
        private sealed class HousingCell
        {
            public float Citizens;
            public float2 Sum;
            public float2 Centre => Citizens > 0f ? Sum / Citizens : float2.zero;
        }

        private static Dictionary<(int, int), HousingCell> GroupHousing(List<ZoneColumnRecord> columns, float cell)
        {
            var result = new Dictionary<(int, int), HousingCell>();
            foreach (var c in columns)
            {
                var citizens = ResidentialCitizensPerColumn(c.Kind);
                if (citizens <= 0f)
                    continue;
                var key = ((int)math.floor(c.Front.x / cell), (int)math.floor(c.Front.y / cell));
                if (!result.TryGetValue(key, out var h))
                    result[key] = h = new HousingCell();
                h.Citizens += citizens;
                h.Sum += c.Front * citizens;
            }
            return result;
        }

        private PlacementContext PlanEssentials()
        {
            _queuedEssentials = 0;
            _essentialPrefabs.Clear();
            var names = new[]
            {
                "WaterTower01", "WaterTower02", "WaterTower03", "WastewaterTreatmentPlant01", "Landfill01", "Cemetery02", "Cemetery01",
                "PoliceStation01", "FireStation01", "MedicalClinic01",
            };
            var prefabs = new Dictionary<string, (Entity Prefab, float2 Size)>();
            foreach (var name in names)
            {
                var p = FindPrefabByName(name);
                if (p == Entity.Null || !EntityManager.HasComponent<ObjectGeometryData>(p) || !EntityManager.HasComponent<BuildingData>(p))
                {
                    Mod.log.Warn($"Essentials: vanilla building {name} not found.");
                    continue;
                }
                prefabs[name] = (p, EntityManager.GetComponentData<ObjectGeometryData>(p).m_Size.xz);
                _essentialPrefabs.Add(p);
            }
            _essentialBaseline = new HashSet<Entity>();
            foreach (var p in _essentialPrefabs)
                _essentialBaseline.UnionWith(QueryEntitiesWithPrefab(p, ComponentType.ReadOnly<ObjectTransform>()));

            // What the housing needs.
            var towerCells = GroupHousing(_zonedColumns, EssentialTowerCellMeters).Values.Where(h => h.Citizens >= EssentialMinCitizens).ToList();
            var plantCells = GroupHousing(_zonedColumns, EssentialPlantCellMeters).Values.Where(h => h.Citizens >= EssentialMinCitizens).OrderByDescending(h => h.Citizens).ToList();
            var total = plantCells.Sum(h => h.Citizens);
            var wants = new List<(string[] Candidates, float2 At, string Label, bool Big)>();
            foreach (var h in towerCells)
                for (var i = 0; i < (int)math.ceil(h.Citizens / CitizensPerWaterTower); i++)
                    wants.Add((new[] { "WaterTower01", "WaterTower02", "WaterTower03" }, h.Centre, "water tower", false));
            foreach (var h in plantCells)
                for (var i = 0; i < (int)math.ceil(h.Citizens / CitizensPerSewagePlant); i++)
                    wants.Add((new[] { "WastewaterTreatmentPlant01" }, h.Centre, "sewage plant", true));
            // City-wide services: spread over the biggest groups, one per group in turn.
            void Spread(string label, string[] candidates, float perBuilding, bool big)
            {
                var count = total >= EssentialMinCitizens ? (int)math.max(1f, math.ceil(total / perBuilding)) : 0;
                for (var i = 0; i < count && plantCells.Count > 0; i++)
                    wants.Add((candidates, plantCells[i % plantCells.Count].Centre, label, big));
            }
            Spread("landfill", new[] { "Landfill01" }, CitizensPerLandfill, true);
            Spread("cemetery", new[] { "Cemetery02", "Cemetery01" }, CitizensPerCemetery, true);
            Spread("police station", new[] { "PoliceStation01" }, CitizensPerPoliceStation, false);
            Spread("fire station", new[] { "FireStation01" }, CitizensPerFireStation, false);
            Spread("clinic", new[] { "MedicalClinic01" }, CitizensPerClinic, false);

            var ctx = NewPlacementContext();
            var counts = new Dictionary<string, int>();
            var left = new Dictionary<string, int>();
            // Big buildings first: they need the most room.
            foreach (var want in wants.OrderByDescending(w => w.Big))
            {
                var candidates = want.Candidates.Where(prefabs.ContainsKey).Select(n => prefabs[n]).OrderByDescending(x => x.Size.x * x.Size.y).ToList();
                if (candidates.Count == 0)
                    continue;
                var prefab = PlaceNear(ctx, candidates, want.At, want.Big ? OsmServiceKind.WastewaterPlant : OsmServiceKind.WaterTower);
                if (prefab == Entity.Null)
                {
                    left[want.Label] = left.TryGetValue(want.Label, out var n) ? n + 1 : 1;
                    continue;
                }
                _queuedEssentials++;
                counts[want.Label] = counts.TryGetValue(want.Label, out var k) ? k + 1 : 1;
            }
            Mod.log.Info($"Essentials: about {total:F0} citizens of zoned housing; {_queuedEssentials} of {wants.Count} buildings placed " +
                         $"({string.Join(", ", counts.OrderBy(x => x.Key).Select(x => $"{x.Value} {x.Key}"))}); found no room for " +
                         $"{(left.Count == 0 ? "none" : string.Join(", ", left.OrderBy(x => x.Key).Select(x => $"{x.Value} {x.Key}")))}; " +
                         $"{ctx.RemovedEdges} path and lot aisle edges and {ctx.RemovedObjects} lots, garages and park buildings under them removed.");
            return ctx;
        }

        /// <summary>
        /// Plans the first candidate that fits near a point: small squares of grounds around the point, then around points
        /// further out (nearest first, up to EssentialSearchMeters), each tried by the utility rule for `rule` (close to
        /// the spot, on a street, nothing in the way).
        /// </summary>
        private Entity PlaceNear(PlacementContext ctx, List<(Entity Prefab, float2 Size)> candidates, float2 at, OsmServiceKind rule)
        {
            var step = EssentialRingHalfMeters;
            var centres = new List<float2> { at };
            for (var dx = -EssentialSearchMeters; dx <= EssentialSearchMeters; dx += step)
                for (var dz = -EssentialSearchMeters; dz <= EssentialSearchMeters; dz += step)
                    if ((dx != 0f || dz != 0f) && math.length(new float2(dx, dz)) <= EssentialSearchMeters)
                        centres.Add(at + new float2(dx, dz));
            foreach (var c in centres.OrderBy(c => math.distance(c, at)))
            {
                // Not near the playable edge: a building there stands where its streets are cut off (one fire station
                // 5 m beyond the edge carried 72 "No Car Access" icons).
                if (!OsmParser.InsidePlayableArea(c, EssentialRingHalfMeters + EssentialEdgeMarginMeters))
                    continue;
                var area = new OsmServiceArea { Kind = rule, IsSite = true, IsSearchSquare = true };
                area.Ring.Add(c + new float2(-EssentialRingHalfMeters, -EssentialRingHalfMeters));
                area.Ring.Add(c + new float2(EssentialRingHalfMeters, -EssentialRingHalfMeters));
                area.Ring.Add(c + new float2(EssentialRingHalfMeters, EssentialRingHalfMeters));
                area.Ring.Add(c + new float2(-EssentialRingHalfMeters, EssentialRingHalfMeters));
                var prefab = PlaceOnSite(ctx, area, candidates, out _, out _);
                if (prefab != Entity.Null)
                    return prefab;
            }
            return Entity.Null;
        }
    }
}
