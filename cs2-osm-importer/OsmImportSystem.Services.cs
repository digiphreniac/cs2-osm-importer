using System;
using System.Collections.Generic;
using System.Linq;
using Game.Buildings;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;
using ObjectTransform = Game.Objects.Transform;

namespace cs2_osm_importer
{
    /// <summary>
    /// OSM public services (OsmParser.Services) placed as vanilla service buildings: for each service, the largest of
    /// its kind's vanilla buildings that fits, front on a street like the game's own placement, with its internal nets
    /// and areas (QueueBuildingWithSubElements).
    ///
    /// A building fits when it stands on no street or path, keeps off the buildings already there (parking garages, park
    /// buildings, other services), and either lies inside the service's site (school grounds, a campus; its front may
    /// reach the street across the sidewalk) or covers the service's own building without covering the buildings around
    /// it. A service where nothing fits is left out, with a log line.
    ///
    /// Inside a site, the campus's own driveways, footpaths, alleys and parking lots, and the importer's parking garages
    /// and park buildings, give way: the vanilla building brings its own, so those under its footprint are deleted.
    /// Streets, cycleways and tracks never give way. Utility buildings (water towers, plants) only displace what is inside a
    /// site; the other services (schools, clinics, fire stations...) also take over footpaths and alleys anywhere under them,
    /// the importer's own garages and park buildings, and the land of neighbouring mapped buildings (OSM buildings are zoning,
    /// not objects), and may overhang a site that is smaller than the vanilla building.
    ///
    /// Placed in the editor, the buildings carry over into a city started on the map: the city marks them Native
    /// (Game.Common.NativeSystem), which only stops them from being moved and from counting towards milestones.
    /// </summary>
    public partial class OsmImportSystem
    {
        private enum ServiceStep { NotStarted, Deleting, Settling, Queueing, WaitingForApply, Done }

        // Full Seattle exited silently twice while the game applied every service building, with its sub-nets, and the
        // deletions under them in one frame (at 19 GB). The deletions go first, then the buildings in small batches.
        private const int ServiceBuildingsPerFrame = 16;
        private const int ServiceDeleteSettleFrames = 10;
        // The planned deletions (thousands of campus paths and driveways on full Seattle) go in small batches with a few
        // frames between: all in one frame, the game stalled for 11 s and then exited silently in most runs.
        private const int ServiceDeletesPerFrame = 100;
        private const int ServiceDeleteGapFrames = 4;
        private List<Entity> _serviceDeletes = new List<Entity>();
        private int _serviceDeleteIndex;
        private PlacementContext _servicePlan;
        private int _serviceQueueIndex;

        // Vanilla buildings per kind, tried largest first.
        private static readonly Dictionary<OsmServiceKind, string[]> ServicePrefabNames = new Dictionary<OsmServiceKind, string[]>
        {
            [OsmServiceKind.ElementarySchool] = new[] { "ElementarySchool01", "ElementarySchool02", "ElementarySchool03" },
            [OsmServiceKind.HighSchool] = new[] { "HighSchool01", "HighSchool02", "HighSchool03" },
            [OsmServiceKind.College] = new[] { "College01" },
            [OsmServiceKind.University] = new[] { "University01", "College01" },
            [OsmServiceKind.Hospital] = new[] { "Hospital01", "MedicalClinic01", "MedicalClinic02" },
            [OsmServiceKind.Clinic] = new[] { "MedicalClinic01", "MedicalClinic02" },
            [OsmServiceKind.Cemetery] = new[] { "Cemetery01", "Cemetery02" },
            [OsmServiceKind.FireStation] = new[] { "FireStation01", "FireHouse01", "FireHouse02" },
            [OsmServiceKind.PoliceStation] = new[] { "PoliceStation01", "PoliceStation03", "PoliceStation02" },
            [OsmServiceKind.Prison] = new[] { "Prison01" },
            [OsmServiceKind.TownHall] = new[] { "CityHall01" },
            [OsmServiceKind.PostOffice] = new[] { "PostOffice01", "PostOffice02" },
            // Utility facilities (the "Power and water" option).
            [OsmServiceKind.WastewaterPlant] = new[] { "WastewaterTreatmentPlant01" },
            [OsmServiceKind.WaterWorks] = new[] { "WaterPumpingStation01" },
            [OsmServiceKind.WaterPumpingStation] = new[] { "WaterPumpingStation01" },
            [OsmServiceKind.WaterTower] = new[] { "WaterTower01", "WaterTower02", "WaterTower03" },
            [OsmServiceKind.PowerPlantGas] = new[] { "GasPowerPlant01" },
            [OsmServiceKind.PowerPlantCoal] = new[] { "CoalPowerPlant01", "SmallCoalPowerPlant01" },
            [OsmServiceKind.PowerPlantNuclear] = new[] { "NuclearPowerPlant01" },
            [OsmServiceKind.PowerPlantSolar] = new[] { "SolarPowerStation01" },
            [OsmServiceKind.WindTurbine] = new[] { "WindTurbine01", "WindTurbine02", "WindTurbine03" },
            // Transit depots (the "Transit lines" option): the lines' vehicles come from them.
            [OsmServiceKind.BusDepot] = new[] { "BusDepot01" },
            [OsmServiceKind.TramDepot] = new[] { "TramDepot01" },
            [OsmServiceKind.SubwayYard] = new[] { "SubwayYard02", "SubwayYard01" },
        };

        // The front edge may stand this far outside a site's outline (the sidewalk between the grounds and the street).
        private const float ServiceSiteFrontReach = 10f;
        // Other points of the building may stand this far outside the site (outline drawing slack).
        private const float ServiceSiteSlack = 2f;
        // Footprint clearance from paths (streets use the parking street clearance).
        private const float ServicePathClearance = 0.5f;
        // The front edge's middle must be this close to a street that takes an entrance.
        private const float ServiceEntranceGap = 6f;
        // A service mapped only as a building may stand this far from the mapped building's middle when the vanilla one
        // cannot cover it (the lot is smaller than the vanilla building and a street runs through it).
        private const float ServiceBuildingMaxMove = 45f;
        // Along the streets inside a big campus: spacing of the spots tried, and how many (middle of the site first).
        private const float ServiceInteriorStep = 24f;
        private const int ServiceInteriorSpots = 160;

        // How far a utility building's centre may stand from its mapped position: small ones (towers, pumps, turbines)
        // and big ones (plants).
        private static float UtilityMaxMove(OsmServiceKind kind) =>
            kind == OsmServiceKind.WaterTower || kind == OsmServiceKind.WaterPumpingStation || kind == OsmServiceKind.WindTurbine ? 50f : 90f;

        private ServiceStep _serviceStep = ServiceStep.NotStarted;
        private int _serviceWaitFrames, _serviceSettleFrames;
        private readonly List<Entity> _serviceDefinitions = new List<Entity>();
        private readonly List<Entity> _generatedServiceEntities = new List<Entity>();
        private readonly HashSet<Entity> _servicePrefabs = new HashSet<Entity>();
        private HashSet<Entity> _serviceBaselineBuildings = new HashSet<Entity>();
        private int _queuedServices;

        private void ResetServiceState()
        {
            _serviceStep = ServiceStep.NotStarted;
            _serviceWaitFrames = 0;
            _serviceSettleFrames = 0;
            _serviceDefinitions.Clear();
            _campusPass = false;
            _campusArmed = false;
        }

        private IEnumerable<Entity> TakeGeneratedServices()
        {
            var entities = _generatedServiceEntities.Where(e => e != Entity.Null && EntityManager.Exists(e)).ToList();
            _generatedServiceEntities.Clear();
            return entities;
        }

        private bool ServiceGroupSelected(OsmServiceGroup group)
        {
            var o = _activeGenerateOptions;
            // Water, sewage and power facilities come with "Power and water"; the rest with "Service buildings".
            if (group == OsmServiceGroup.Utilities)
                return o.GenerateUtilities;
            // Depots come with the lines that need them.
            if (group == OsmServiceGroup.Transit)
                return o.GenerateTransit && o.TransitLines;
            if (!o.GenerateServices)
                return false;
            switch (group)
            {
                case OsmServiceGroup.Education: return o.ServicesEducation;
                case OsmServiceGroup.Health: return o.ServicesHealth;
                case OsmServiceGroup.FirePolice: return o.ServicesFirePolice;
                default: return o.ServicesAdminPost;
            }
        }

        /// <summary>One step per call. True while the service work needs more frames.</summary>
        private bool ProcessServiceStep()
        {
            try
            {
                switch (_serviceStep)
                {
                    case ServiceStep.NotStarted:
                        _serviceStep = ServiceStep.Done;
                        // The first pass places the service buildings; a second pass, armed after zoning, places the campus
                        // office buildings on the zoned land (OsmImportSystem.Campus).
                        var wantServices = !_campusPass && ((_activeGenerateOptions?.GenerateServices ?? false) || (_activeGenerateOptions?.GenerateUtilities ?? false) ||
                                                              ((_activeGenerateOptions?.GenerateTransit ?? false) && _activeGenerateOptions.TransitLines)) &&
                                           _document != null && _document.ServiceAreas.Count > 0;
                        var wantCampus = _campusPass && CampusBuildingsWanted;
                        if (!wantServices && !wantCampus)
                            return false;
                        var services = wantServices
                            ? _document.ServiceAreas.Where(s => s.Kind != OsmServiceKind.CampusOffice && ServiceGroupSelected(OsmParser.ServiceGroup(s.Kind))).ToList()
                            : wantCampus
                                ? _document.ServiceAreas.Where(s => s.Kind == OsmServiceKind.CampusOffice).ToList()
                                : new List<OsmServiceArea>();
                        if (services.Count == 0 && !wantCampus)
                            return false;
                        SetStatus(wantCampus ? L("OsmImporter.Status.BuildingCampus", "Placing campus buildings...") : LF("OsmImporter.Status.BuildingServices", "Placing {0} public service buildings...", services.Count));
                        _servicePlan = QueueServices(services);
                        if (_servicePlan.Buildings.Count == 0)
                            return false;
                        _serviceDeletes = OrderedPlannedDeletes(_servicePlan);
                        _serviceDeleteIndex = 0;
                        _serviceStep = ServiceStep.Deleting;
                        _serviceWaitFrames = 0;
                        _serviceQueueIndex = 0;
                        return true;

                    case ServiceStep.Deleting:
                        if (_serviceWaitFrames > 0)
                        {
                            _serviceWaitFrames--;
                            return true;
                        }
                        _serviceDeleteIndex = DeletePlannedBatch(_serviceDeletes, _serviceDeleteIndex, ServiceDeletesPerFrame);
                        if (_serviceDeleteIndex < _serviceDeletes.Count)
                        {
                            _serviceWaitFrames = ServiceDeleteGapFrames;
                            return true;
                        }
                        _serviceDeletes = new List<Entity>();
                        _serviceStep = ServiceStep.Settling;
                        _serviceWaitFrames = 0;
                        return true;

                    case ServiceStep.Settling:
                        if (++_serviceWaitFrames < ServiceDeleteSettleFrames)
                            return true;
                        _serviceStep = ServiceStep.Queueing;
                        return true;

                    case ServiceStep.Queueing:
                        _serviceQueueIndex = QueuePlannedBuildings(_servicePlan, _serviceQueueIndex, ServiceBuildingsPerFrame, _serviceDefinitions);
                        if (_serviceQueueIndex < _servicePlan.Buildings.Count)
                            return true;
                        _servicePlan = null;
                        _serviceStep = ServiceStep.WaitingForApply;
                        _serviceWaitFrames = 0;
                        _serviceSettleFrames = 0;
                        return true;

                    case ServiceStep.WaitingForApply:
                        _serviceWaitFrames++;
                        if (!DefinitionsApplied(_serviceDefinitions, ref _serviceSettleFrames) && _serviceWaitFrames < MaxApplyWaitFrames)
                            return true;
                        var built = 0;
                        foreach (var p in _servicePrefabs)
                            foreach (var e in QueryEntitiesWithPrefab(p, ComponentType.ReadOnly<ObjectTransform>()))
                                if (!_serviceBaselineBuildings.Contains(e) && !EntityManager.HasComponent<Owner>(e))
                                {
                                    _generatedServiceEntities.Add(e);
                                    built++;
                                }
                        HasGeneratedAssets |= built > 0;
                        Mod.log.Info($"Services built: {built}/{_queuedServices} service buildings (after {_serviceWaitFrames} frames); " +
                                     $"{DestroyProcessedDefinitions(_serviceDefinitions)} processed definitions cleared.");
                        _serviceStep = ServiceStep.Done;
                        _postStepSettle = true;
                        return true;

                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                Mod.log.Error(ex);
                _serviceStep = ServiceStep.Done;
                return false;
            }
        }

        /// <summary>An oriented rectangle on the ground: centre, front direction (unit), width across it, depth along it.</summary>
        private struct Footprint
        {
            public float2 Center, Front;
            public float Width, Depth;

            public float2 Side => new float2(Front.y, -Front.x);

            public IEnumerable<float2> Corners()
            {
                var s = Side * (Width * 0.5f);
                var f = Front * (Depth * 0.5f);
                yield return Center + s + f;
                yield return Center - s + f;
                yield return Center - s - f;
                yield return Center + s - f;
            }

            /// <summary>Points on a grid of at most `step` metres over the footprint (edges included), with their depth fraction (1 = front).</summary>
            public IEnumerable<(float2 P, float Front)> Samples(float step, float inset)
            {
                var nw = math.max(1, (int)math.ceil((Width - 2f * inset) / step));
                var nd = math.max(1, (int)math.ceil((Depth - 2f * inset) / step));
                for (var i = 0; i <= nw; i++)
                for (var j = 0; j <= nd; j++)
                {
                    var w = -Width * 0.5f + inset + (Width - 2f * inset) * i / nw;
                    var d = -Depth * 0.5f + inset + (Depth - 2f * inset) * j / nd;
                    yield return (Center + Side * w + Front * d, (float)j / nd);
                }
            }

            public bool Contains(float2 p, float margin = 0f)
            {
                var d = p - Center;
                return math.abs(math.dot(d, Side)) <= Width * 0.5f - margin && math.abs(math.dot(d, Front)) <= Depth * 0.5f - margin;
            }

            /// <summary>Separating-axis overlap of two rectangles.</summary>
            public bool Overlaps(Footprint o)
            {
                foreach (var axis in new[] { Front, Side, o.Front, o.Side })
                {
                    float min1 = float.MaxValue, max1 = float.MinValue, min2 = float.MaxValue, max2 = float.MinValue;
                    foreach (var c in Corners()) { var v = math.dot(c, axis); min1 = math.min(min1, v); max1 = math.max(max1, v); }
                    foreach (var c in o.Corners()) { var v = math.dot(c, axis); min2 = math.min(min2, v); max2 = math.max(max2, v); }
                    if (max1 <= min2 || max2 <= min1)
                        return false;
                }
                return true;
            }
        }

        /// <summary>Plans every service building (nothing is queued or deleted yet; see the Settling and Queueing steps).</summary>
        private PlacementContext QueueServices(List<OsmServiceArea> services)
        {
            _queuedServices = 0;
            _servicePrefabs.Clear();
            var prefabsByKind = new Dictionary<OsmServiceKind, List<(Entity Prefab, float2 Size)>>();
            var missing = new List<string>();
            foreach (var pair in ServicePrefabNames)
            {
                var list = new List<(Entity, float2)>();
                foreach (var name in pair.Value)
                {
                    var p = FindPrefabByName(name);
                    if (p == Entity.Null || !EntityManager.HasComponent<ObjectGeometryData>(p) || !EntityManager.HasComponent<BuildingData>(p))
                    {
                        missing.Add(name);
                        continue;
                    }
                    list.Add((p, EntityManager.GetComponentData<ObjectGeometryData>(p).m_Size.xz));
                    _servicePrefabs.Add(p);
                }
                prefabsByKind[pair.Key] = list.OrderByDescending(x => x.Item2.x * x.Item2.y).ToList();
            }
            if (missing.Count > 0)
                Mod.log.Warn($"Services: vanilla buildings not found: {string.Join(", ", missing.Distinct())}.");

            // Zone university campuses: office buildings on the zoned campus land share this plan (OsmImportSystem.Campus).
            var campusPrefabs = _campusPass && CampusBuildingsWanted ? FindCampusPrefabs() : new List<CampusPrefab>();
            foreach (var c in campusPrefabs)
                _servicePrefabs.Add(c.Prefab);
            if (campusPrefabs.Count > 0)
                prefabsByKind[OsmServiceKind.CampusOffice] = campusPrefabs
                    .Select(c => (c.Prefab, EntityManager.GetComponentData<ObjectGeometryData>(c.Prefab).m_Size.xz))
                    .OrderByDescending(c => c.Item2.x * c.Item2.y).ToList();

            _serviceBaselineBuildings = new HashSet<Entity>();
            foreach (var p in _servicePrefabs)
                _serviceBaselineBuildings.UnionWith(QueryEntitiesWithPrefab(p, ComponentType.ReadOnly<ObjectTransform>()));

            var ctx = NewPlacementContext();
            var skipped = new Dictionary<string, int>();
            var loggedSkips = 0;
            var counts = new Dictionary<string, int>();
            // Large services first: a campus gets its building before a clinic on its edge takes the spot.
            foreach (var service in services.OrderByDescending(s => s.IsSite).ThenByDescending(s => ParkingGeometry.SignedArea(s.Ring)))
            {
                var candidates = prefabsByKind.TryGetValue(service.Kind, out var c) ? c : null;
                if (candidates == null || candidates.Count == 0)
                    continue;
                if (service.Kind == OsmServiceKind.CampusOffice)
                    candidates = CampusCandidates(service, candidates);
                var prefab = PlaceOnSite(ctx, service, candidates, out var reason, out _);
                if (prefab == Entity.Null)
                {
                    // Counted by reason without the blocking nets (those are in the per-service line).
                    var key = reason.IndexOf(" (", StringComparison.Ordinal) is var cut && cut > 0 ? reason.Substring(0, cut) : reason;
                    skipped[key] = skipped.TryGetValue(key, out var n) ? n + 1 : 1;
                    if (loggedSkips++ < 40)
                        Mod.log.Info($"Service {service.Kind} '{service.Name}' ({service.Id}) at ({ParkingGeometry.Centroid(service.Ring).x:F0}, {ParkingGeometry.Centroid(service.Ring).y:F0}): not placed, {reason}.");
                    continue;
                }
                _queuedServices++;
                var prefabName = _prefabSystem.GetPrefabName(prefab);
                counts[prefabName] = counts.TryGetValue(prefabName, out var k) ? k + 1 : 1;
            }

            if (campusPrefabs.Count > 0)
            {
                var campusPlanned = PlanCampusBuildings(ctx, campusPrefabs);
                _queuedServices += campusPlanned;
                Mod.log.Info($"Campus: {campusPlanned} office buildings planned on zoned campus land ({campusPrefabs.Count} office prefabs, {_campusFronts.Count} campus columns).");
            }

            Mod.log.Info($"Services: {_queuedServices} of {services.Count} public services placed ({string.Join(", ", counts.OrderBy(x => x.Key).Select(x => $"{x.Key}={x.Value}"))}); " +
                         $"not placed: {(skipped.Count == 0 ? "none" : string.Join(", ", skipped.OrderByDescending(x => x.Value).Select(x => $"{x.Key} {x.Value}")))}; " +
                         $"{ctx.RemovedEdges} campus driveway, path and lot aisle edges and {ctx.RemovedObjects} parking lots, garages and park buildings under them removed.");
            return ctx;
        }

        /// <summary>What the plan deletes, in the order that is safe in batches: objects, then edges, then the nodes they leave.</summary>
        private List<Entity> OrderedPlannedDeletes(PlacementContext ctx)
        {
            var all = ctx.Deletes.Where(x => EntityManager.Exists(x) && !EntityManager.HasComponent<Deleted>(x)).Distinct().ToList();
            int Rank(Entity e) => EntityManager.HasComponent<Edge>(e) ? 1 : EntityManager.HasComponent<Game.Net.Node>(e) ? 2 : 0;
            return all.OrderBy(Rank).ToList();
        }

        /// <summary>Marks up to <paramref name="count"/> of the entities from <paramref name="start"/> Deleted; returns the next index.</summary>
        private int DeletePlannedBatch(List<Entity> entities, int start, int count)
        {
            var end = Math.Min(entities.Count, start + count);
            var batch = entities.Skip(start).Take(end - start).Where(e => EntityManager.Exists(e) && !EntityManager.HasComponent<Deleted>(e)).ToArray();
            if (batch.Length > 0)
                using (var array = new Unity.Collections.NativeArray<Entity>(batch, Unity.Collections.Allocator.Temp))
                {
                    EntityManager.AddComponent<Deleted>(array);
                    EntityManager.AddComponent<Updated>(array);
                }
            return end;
        }

        /// <summary>Deletes what the planned buildings replace (one frame).</summary>
        private void ApplyPlannedDeletes(PlacementContext ctx)
        {
            var delete = ctx.Deletes.Where(x => EntityManager.Exists(x) && !EntityManager.HasComponent<Deleted>(x)).Distinct().ToList();
            if (delete.Count == 0)
                return;
            using (var array = new Unity.Collections.NativeArray<Entity>(delete.ToArray(), Unity.Collections.Allocator.Temp))
            {
                EntityManager.AddComponent<Deleted>(array);
                EntityManager.AddComponent<Updated>(array);
            }
        }

        /// <summary>Queues up to <paramref name="count"/> planned buildings from <paramref name="start"/>; returns the next index.</summary>
        private int QueuePlannedBuildings(PlacementContext ctx, int start, int count, List<Entity> definitions)
        {
            var end = Math.Min(ctx.Buildings.Count, start + count);
            for (var i = start; i < end; i++)
            {
                var b = ctx.Buildings[i];
                QueueBuildingWithSubElements(b.Prefab, b.Position, b.Rotation, b.Seed, definitions);
            }
            return end;
        }

        /// <summary>What a building placement needs to know about the map, built once per placement step.</summary>
        private sealed class PlacementContext
        {
            public ParkingStreetIndex Streets;
            public ServiceNetIndex Nets;
            // Buildings already standing (parking garages, park buildings, services, the map's own): new ones keep off them.
            public List<(Footprint Footprint, Entity Entity)> Placed;
            // The importer's own lots, garages and park buildings: these give way inside a site.
            public HashSet<Entity> Generated;
            public HashSet<Entity> UniqueUsed = new HashSet<Entity>();
            public int RemovedEdges, RemovedObjects;
            // The plan: what to delete, then which buildings to queue (ApplyPlannedDeletes, QueuePlannedBuildings).
            public List<Entity> Deletes = new List<Entity>();
            public List<(Entity Prefab, float3 Position, quaternion Rotation, int Seed)> Buildings = new List<(Entity, float3, quaternion, int)>();
        }

        private PlacementContext NewPlacementContext()
        {
            var ctx = new PlacementContext
            {
                Placed = new List<(Footprint, Entity)>(),
                Generated = new HashSet<Entity>(_generatedParkingSurfaces.Concat(_generatedParkEntities)),
            };
            foreach (var e in QueryEntities(ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<ObjectTransform>(), ComponentType.ReadOnly<PrefabRef>()))
            {
                var prefab = EntityManager.GetComponentData<PrefabRef>(e).m_Prefab;
                if (!EntityManager.HasComponent<ObjectGeometryData>(prefab) || EntityManager.HasComponent<Owner>(e) || EntityManager.HasComponent<Deleted>(e))
                    continue;
                var t = EntityManager.GetComponentData<ObjectTransform>(e);
                var size = EntityManager.GetComponentData<ObjectGeometryData>(prefab).m_Size;
                var front = math.mul(t.m_Rotation, new float3(0f, 0f, 1f)).xz;
                ctx.Placed.Add((new Footprint { Center = t.m_Position.xz, Front = math.normalizesafe(front, new float2(0f, 1f)), Width = size.x, Depth = size.z }, e));
            }
            ctx.Streets = new ParkingStreetIndex(this);
            ctx.Nets = new ServiceNetIndex(this);
            return ctx;
        }

        /// <summary>
        /// Plans the largest candidate that fits on the area (see TryPlaceService): what gives way under it goes into the
        /// context's deletes, the building into its buildings. Entity.Null and a reason when nothing fits.
        /// </summary>
        private Entity PlaceOnSite(PlacementContext ctx, OsmServiceArea area, List<(Entity Prefab, float2 Size)> candidates,
            out string reason, out Footprint footprint)
        {
            reason = TryPlaceService(area, candidates, ctx.Streets, ctx.Nets, ctx.Placed, ctx.Generated, ctx.UniqueUsed, out var prefab, out footprint, out var removeEdges, out var removeObjects);
            if (prefab == Entity.Null)
                return Entity.Null;
            if (removeEdges.Count > 0 || removeObjects.Count > 0)
            {
                // The campus's own nets, lots and buildings under the new building go first.
                ctx.Deletes.AddRange(removeObjects);
                ctx.Deletes.AddRange(removeEdges);
                ctx.Deletes.AddRange(FindNodesOnlyUsedBy(removeEdges));
                // Later plans must not take these again.
                ctx.Nets.Forget(removeEdges);
                ctx.Placed.RemoveAll(p => removeObjects.Contains(p.Entity));
                ctx.RemovedEdges += removeEdges.Count;
                ctx.RemovedObjects += removeObjects.Count;
            }
            ctx.Placed.Add((footprint, Entity.Null));
            if (EntityManager.HasComponent<UniqueObjectData>(prefab))
                ctx.UniqueUsed.Add(prefab);
            var rotation = quaternion.RotateY(math.atan2(footprint.Front.x, footprint.Front.y));
            ctx.Buildings.Add((prefab, Lift(footprint.Center), rotation, (int)(area.Id & 0x7fffffff)));
            return prefab;
        }

        /// <summary>True when the nearest street that takes entrances is in front of a front edge (within 60 degrees of the front direction), or the front middle already touches it.</summary>
        private static bool StreetFacesFront(ParkingStreetIndex streets, float2 frontMiddle, float2 front)
        {
            foreach (var s in streets.Near(frontMiddle - (ServiceEntranceGap + 12f), frontMiddle + (ServiceEntranceGap + 12f)))
            {
                if (s.Half <= 0f)
                    continue;
                var gap = ParkingGeometry.DistanceToSegment(frontMiddle, s.A, s.B) - s.Half;
                if (gap > ServiceEntranceGap)
                    continue;
                if (gap <= 0.5f)
                    return true;
                var toStreet = math.normalizesafe(ParkingGeometry.ClosestOnSegment(frontMiddle, s.A, s.B) - frontMiddle);
                if (math.dot(toStreet, front) >= 0.5f)
                    return true;
            }
            return false;
        }

        /// <summary>The largest candidate that fits on a street-facing side of the service, or a reason none does.</summary>
        private string TryPlaceService(OsmServiceArea service, List<(Entity Prefab, float2 Size)> candidates, ParkingStreetIndex streets, ServiceNetIndex nets,
            List<(Footprint Footprint, Entity Entity)> placed, HashSet<Entity> generated, HashSet<Entity> uniqueUsed, out Entity prefab, out Footprint footprint,
            out HashSet<Entity> removeEdges, out HashSet<Entity> removeObjects)
        {
            prefab = Entity.Null;
            footprint = default;
            removeEdges = new HashSet<Entity>();
            removeObjects = new HashSet<Entity>();
            // Inside the site (or across the sidewalk at its edge): a point the campus owns.
            // For a service mapped only as a building, its outline stands for the site: the footpaths and alleys at and around
            // it go when the (larger) vanilla building covers them, like a campus's own.
            bool OnSite(float2 p) => ParkingGeometry.Contains(service.Ring, p) || ParkingGeometry.DistanceToRing(service.Ring, p) <= ServiceSiteFrontReach;
            // Schools, clinics and the like are bigger as vanilla buildings than most mapped lots, and nothing mapped is built
            // as a game object (OSM buildings are zoning only), so they may take over footpaths and alleys under them anywhere,
            // importer parking garages and park buildings, and the land of neighbouring mapped buildings. Streets still never give way.
            var takeOver = OsmParser.ServiceGroup(service.Kind) != OsmServiceGroup.Utilities;
            // A road wholly inside the grounds that ends inside them (a school's access road or loop, a dead end into the
            // playground): the campus's own, so it gives way like its driveways. A public street never qualifies: both its
            // ends meet other streets outside the grounds.
            // Never on an essential service's search square: that is no campus, and a public street the game split into
            // short pieces (at a junction and a footway crossing) passed the test there. A clinic or water tower placed
            // near Westlake Avenue and Virginia Street in full Seattle took both streets' pieces and cut the streetcar.
            bool CampusRoad(ServiceNetIndex.Hit h)
            {
                if (!service.IsSite || service.IsSearchSquare || !h.Road || EntityManager.HasComponent<Owner>(h.Edge) || !OnSite(h.EdgeA) || !OnSite(h.EdgeB) ||
                    !EntityManager.HasComponent<Edge>(h.Edge))
                    return false;
                var edge = EntityManager.GetComponentData<Edge>(h.Edge);
                foreach (var node in new[] { edge.m_Start, edge.m_End })
                {
                    if (!EntityManager.HasComponent<Game.Net.Node>(node))
                        continue;
                    var at = EntityManager.GetComponentData<Game.Net.Node>(node).m_Position.xz;
                    if (!ParkingGeometry.Contains(service.Ring, at))
                        continue;
                    var inside = true;
                    if (EntityManager.HasBuffer<ConnectedEdge>(node))
                        foreach (var c in EntityManager.GetBuffer<ConnectedEdge>(node, true))
                        {
                            if (c.m_Edge == h.Edge || !EntityManager.Exists(c.m_Edge) || EntityManager.HasComponent<Deleted>(c.m_Edge))
                                continue;
                            if (!nets.ByEdge.TryGetValue(c.m_Edge, out var other) || !OnSite(other.EdgeA) || !OnSite(other.EdgeB))
                            {
                                inside = false;
                                break;
                            }
                        }
                    if (inside)
                        return true;
                }
                return false;
            }
            // A subway yard's site: the yard tracks OSM maps there give way to the vanilla yard's own (its track ends are then
            // joined to the imported network, OsmImportSystem.Transit.QueueYardConnections). Left in place, they cross the
            // yard's exits and the joins come out too sharp for track lanes: the Link yard in Seattle had "No Train Access".
            bool YardTrack(ServiceNetIndex.Hit h) =>
                service.Kind == OsmServiceKind.SubwayYard && h.SubwayTrack && (OnSite(h.EdgeA) || OnSite(h.EdgeB));
            var rect = ParkingGeometry.MinAreaRectangle(service.Ring);
            var frontages = streets.FindFrontages(rect);
            // A big campus (a university or college with its own streets) has no street along its outline that a building could
            // face, or none with room: its buildings stand along the streets inside it. Spots every ServiceInteriorStep metres
            // along each street in or at the site, on both sides, middle of the site first. Gap -1 marks such an exact spot.
            if (service.IsSite && takeOver)
            {
                var b = ParkingGeometry.Bounds(service.Ring);
                var interior = new List<(float2 Front, float2 Outside, float Gap)>();
                foreach (var seg in streets.Near(new float2(b.x, b.y) - 20f, new float2(b.z, b.w) + 20f))
                {
                    if (seg.Half <= 0f)
                        continue;
                    var length = math.distance(seg.A, seg.B);
                    var dir = length > 0.01f ? (seg.B - seg.A) / length : float2.zero;
                    if (length < 0.01f)
                        continue;
                    var n = new float2(-dir.y, dir.x);
                    for (var t = ServiceInteriorStep * 0.5f; t < length; t += ServiceInteriorStep)
                    {
                        var p = seg.A + dir * t;
                        if (!OnSite(p))
                            continue;
                        foreach (var sign in new[] { 1f, -1f })
                            interior.Add((-n * sign, p + n * (sign * (seg.Half + 0.3f)), -1f));
                    }
                }
                var siteMiddle = ParkingGeometry.Centroid(service.Ring);
                interior = interior.Distinct().OrderBy(f => math.distancesq(f.Outside, siteMiddle)).Take(ServiceInteriorSpots).ToList();
                frontages.AddRange(interior);
            }
            if (frontages.Count == 0)
                return "no street in front";
            var centroid = ParkingGeometry.Centroid(service.Ring);
            // The furthest a failure got, for the log: street/path < other building < outline.
            var reason = "too small for any vanilla building";
            var rank = 0;
            var blockers = new Dictionary<string, int>();
            void Fail(int r, string text)
            {
                if (r > rank)
                {
                    rank = r;
                    reason = text;
                }
            }

            foreach (var (prefabEntity, size) in candidates)
            {
                if (uniqueUsed.Contains(prefabEntity))
                {
                    Fail(1, "its vanilla building is unique and already placed");
                    continue;
                }
                foreach (var (front, outside, gap) in frontages)
                {
                    var side = new float2(front.y, -front.x);
                    // Along this side of the outline: from the outline's middle and both ends to the nearest street point.
                    var along = math.abs(math.dot(side, rect.AxisU)) > 0.5f ? rect.SizeU : rect.SizeV;
                    var latMiddle = math.dot(rect.Center - outside, side);
                    var room = math.max(0f, (along - size.x) * 0.5f);
                    // The middle first, then outwards every 16 m to both ends, then the street point itself.
                    var laterals = new List<float> { 0f };
                    if (gap >= 0f)
                    {
                        laterals.Insert(0, latMiddle);
                        for (var off = 16f; off < room; off += 16f)
                        {
                            laterals.Add(latMiddle - off);
                            laterals.Add(latMiddle + off);
                        }
                        laterals.Add(latMiddle - room);
                        laterals.Add(latMiddle + room);
                    }
                    // Spots beside a street that crosses the grounds are added as the search meets it (below).
                    for (var lateralIndex = 0; lateralIndex < laterals.Count; lateralIndex++)
                    {
                        var lateral = laterals[lateralIndex];
                        var fp = new Footprint { Center = outside + side * lateral - front * (size.y * 0.5f), Front = front, Width = size.x, Depth = size.y };
                        var frontMiddle = fp.Center + front * (size.y * 0.5f);
                        if (streets.EntranceRoadGap(frontMiddle) > ServiceEntranceGap)
                        {
                            Fail(2, "no usable street entrance");
                            continue;
                        }
                        // The street must lie in front of the front edge, not beside it: a small tower beside a wide street, its
                        // front facing along the street, was 4 m from the street's edge and still got no road link (two of the
                        // 79 water towers, with no pipe either).
                        if (!StreetFacesFront(streets, frontMiddle, front))
                        {
                            Fail(2, "the street is beside it, not in front");
                            continue;
                        }
                        if (!FrontLinksReachStreet(FrontLinks(prefabEntity), fp.Center, front, streets, FrontLinkWideReach))
                        {
                            Fail(2, "its roads and paths would not reach the street");
                            continue;
                        }
                        // A pedestrian street or highway within the game's 8.4 m connection reach of the front would take the
                        // building's link instead of the street: only a campus driveway there may stay, and it goes.
                        var linkRivals = new List<ServiceNetIndex.Hit>();
                        if (streets.NonEntranceRoadNear(frontMiddle, 8.4f))
                        {
                            linkRivals = nets.Near(frontMiddle, 8.4f).Where(h => h.Name.StartsWith("Pedestrian Street", StringComparison.Ordinal) || h.Name.StartsWith("Highway", StringComparison.Ordinal)).ToList();
                            if (linkRivals.Count == 0 || linkRivals.Any(h => !(h.Minor && OnSite(h.EdgeA) && OnSite(h.EdgeB))))
                            {
                                Fail(2, "no usable street entrance");
                                continue;
                            }
                        }
                        var under = nets.Under(fp);
                        under.AddRange(linkRivals.Where(h => !under.Contains(h)));
                        // A driveway, alley or footpath gives way when it reaches into the grounds (one end on the site: a path from the
                        // campus out to the street is the campus's own); a campus road only when it lies wholly inside.
                        var blocking = under.Where(h => !((h.Minor && (takeOver || OnSite(h.EdgeA) || OnSite(h.EdgeB))) || CampusRoad(h) || YardTrack(h))).ToList();
                        if (blocking.Count > 0)
                        {
                            foreach (var n in blocking.Select(h => h.Name).Distinct())
                                blockers[n] = blockers.TryGetValue(n, out var bn) ? bn + 1 : 1;
                            // A street that crosses the grounds (the site outline spans it) splits them: try the spots just beside it,
                            // on either side, for the same front.
                            if (laterals.Count < 48)
                                foreach (var h in blocking)
                                {
                                    var l0 = math.dot(h.A - outside, side);
                                    var l1 = math.dot(h.B - outside, side);
                                    var reach = h.Half + ServicePathClearance + 0.5f + size.x * 0.5f;
                                    foreach (var shifted in new[] { math.max(l0, l1) + reach, math.min(l0, l1) - reach })
                                        if (!laterals.Any(l => math.abs(l - shifted) < 1.5f))
                                            laterals.Add(shifted);
                                }
                            Fail(3, "a street or path runs through every spot");
                            continue;
                        }
                        var inTheWay = placed.Where(o => o.Footprint.Overlaps(fp)).ToList();
                        if (inTheWay.Any(o => !(generated.Contains(o.Entity) && (takeOver || OnSite(o.Footprint.Center)))))
                        {
                            Fail(4, "another building stands in the way");
                            continue;
                        }
                        if (OsmParser.ServiceGroup(service.Kind) == OsmServiceGroup.Utilities)
                        {
                            // A water tower, pump or plant belongs where the map has it: close to that position, not
                            // necessarily covering the mapped building (a tower is a few metres, the vanilla one 16 m)
                            // or inside grounds that were never mapped.
                            if (math.distance(fp.Center, centroid) > UtilityMaxMove(service.Kind))
                            {
                                Fail(5, "too far from the mapped position");
                                continue;
                            }
                        }
                        else if (service.IsSite)
                        {
                            // Grounds smaller than the vanilla building: it may overhang their edge when its middle stands on them.
                            var fits = takeOver
                                ? ParkingGeometry.Contains(service.Ring, fp.Center) || ParkingGeometry.DistanceToRing(service.Ring, fp.Center) <= ServiceSiteFrontReach
                                : !fp.Samples(8f, 0f).Any(s => !ParkingGeometry.Contains(service.Ring, s.P) &&
                                                               ParkingGeometry.DistanceToRing(service.Ring, s.P) > (s.Front >= 0.99f ? ServiceSiteFrontReach : ServiceSiteSlack));
                            if (!fits)
                            {
                                Fail(5, "the vanilla building does not fit inside the grounds");
                                continue;
                            }
                        }
                        else
                        {
                            if (!fp.Contains(centroid) && !(takeOver && math.distance(fp.Center, centroid) <= ServiceBuildingMaxMove))
                            {
                                Fail(5, "the vanilla building cannot cover the OSM building");
                                continue;
                            }
                            if (!takeOver && service.Obstacles.Any(o => o.Any(p => fp.Contains(p, 1f)) || fp.Contains(ParkingGeometry.Centroid(o), 1f)))
                            {
                                Fail(6, "the vanilla building would cover neighbouring buildings");
                                continue;
                            }
                        }
                        // What goes for this building: worked out first, because the street it faces may be among it (an alley or
                        // driveway under the footprint, or a stub chain: 12 of 79 water towers stood where the street they faced
                        // was deleted for them or for a building planned before them, with no road link and no pipe).
                        var edgesOut = new HashSet<Entity>();
                        var objectsOut = new HashSet<Entity>();
                        foreach (var h in under)
                        {
                            // A lot's aisle goes with its whole lot (the surface owns the aisles and stalls).
                            if (EntityManager.HasComponent<Owner>(h.Edge) && EntityManager.GetComponentData<Owner>(h.Edge).m_Owner != Entity.Null)
                                objectsOut.Add(EntityManager.GetComponentData<Owner>(h.Edge).m_Owner);
                            else
                                edgesOut.Add(h.Edge);
                        }
                        foreach (var o in inTheWay)
                            objectsOut.Add(o.Entity);
                        // A campus path or driveway left ending where a removed one went on would be a dead-end stub: it goes too.
                        for (var round = 0; round < 8; round++)
                        {
                            var stubs = new List<Entity>();
                            foreach (var removed in edgesOut)
                            {
                                if (!EntityManager.HasComponent<Edge>(removed))
                                    continue;
                                var edge = EntityManager.GetComponentData<Edge>(removed);
                                foreach (var node in new[] { edge.m_Start, edge.m_End })
                                {
                                    if (!EntityManager.HasBuffer<ConnectedEdge>(node))
                                        continue;
                                    var left = new List<Entity>();
                                    foreach (var c in EntityManager.GetBuffer<ConnectedEdge>(node, true))
                                        if (!edgesOut.Contains(c.m_Edge) && EntityManager.Exists(c.m_Edge) && !EntityManager.HasComponent<Deleted>(c.m_Edge))
                                            left.Add(c.m_Edge);
                                    if (left.Count == 1 && nets.ByEdge.TryGetValue(left[0], out var hit) && (hit.Minor || CampusRoad(hit)) && (OnSite(hit.EdgeA) || OnSite(hit.EdgeB) || (takeOver && (math.distance(hit.EdgeA, fp.Center) < math.length(size) * 0.5f + 15f || math.distance(hit.EdgeB, fp.Center) < math.length(size) * 0.5f + 15f))) &&
                                        !EntityManager.HasComponent<Owner>(left[0]))
                                        stubs.Add(left[0]);
                                }
                            }
                            if (stubs.Count == 0)
                                break;
                            edgesOut.UnionWith(stubs);
                        }
                        if (!nets.Near(frontMiddle, ServiceEntranceGap).Any(h => h.Street && !edgesOut.Contains(h.Edge)))
                        {
                            Fail(2, "the street it would face is removed with what is under it");
                            continue;
                        }
                        prefab = prefabEntity;
                        footprint = fp;
                        removeEdges.UnionWith(edgesOut);
                        removeObjects.UnionWith(objectsOut);
                        return null;
                    }
                }
            }
            return rank == 3 ? reason + " (" + string.Join(", ", blockers.OrderByDescending(b => b.Value).Take(4).Select(b => b.Key + " " + b.Value)) + ")" : reason;
        }

        /// <summary>Every net edge (streets, paths, tracks, lot aisles) on a grid, with its prefab name.</summary>
        private sealed class ServiceNetIndex
        {
            private const float Cell = 32f;
            private readonly Dictionary<(int, int), List<Hit>> _cells = new Dictionary<(int, int), List<Hit>>();
            public readonly Dictionary<Entity, Hit> ByEdge = new Dictionary<Entity, Hit>();
            private readonly HashSet<Entity> _forgotten = new HashSet<Entity>();

            /// <summary>Edges planned for deletion: no longer under or near anything.</summary>
            public void Forget(IEnumerable<Entity> edges) => _forgotten.UnionWith(edges);

            internal sealed class Hit
            {
                public Entity Edge;
                public string Name;
                // A driveway, alley, footpath or lot aisle (not a street, cycleway or track): gives way inside a site.
                public bool Minor;
                // A street that takes building entrances: a road with car lanes' prefab, not a pedestrian street, highway, track or lot aisle.
                public bool Street;
                // A road with car lanes (not a track, highway, cycleway or footpath): a campus road may give way inside a site.
                public bool Road;
                // Imported (not a building's own) subway track: the yard tracks OSM maps inside a subway yard's site give way
                // to the vanilla yard, which brings its own track fan.
                public bool SubwayTrack;
                public float2 EdgeA, EdgeB;
                public float2 A, B;
                public float Half;
            }

            public ServiceNetIndex(OsmImportSystem system)
            {
                var em = system.EntityManager;
                foreach (var e in system.QueryEntities(ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>(), ComponentType.ReadOnly<PrefabRef>()))
                {
                    var prefab = em.GetComponentData<PrefabRef>(e).m_Prefab;
                    if (!em.HasComponent<NetGeometryData>(prefab))
                        continue;
                    var name = system._prefabSystem.GetPrefabName(prefab);
                    var half = em.GetComponentData<NetGeometryData>(prefab).m_DefaultWidth * 0.5f;
                    var curve = em.GetComponentData<Curve>(e).m_Bezier;
                    var lower = name.ToLowerInvariant();
                    var minor = !em.HasComponent<TrackData>(prefab) &&
                                (lower.StartsWith("pedestrian street") || lower.Contains("alley") || name == ParkingPathPrefabName ||
                                 (!em.HasComponent<RoadData>(prefab) && !lower.Contains("bike") && !lower.Contains("cycle")));
                    var isStreet = em.HasComponent<RoadData>(prefab) && !em.HasComponent<TrackData>(prefab) && !em.HasComponent<Owner>(e) &&
                                   !lower.Contains("pedestrian") && !lower.Contains("highway") && !lower.Contains("bike") && !lower.Contains("cycle");
                    var isRoad = em.HasComponent<RoadData>(prefab) && !em.HasComponent<TrackData>(prefab) && !lower.Contains("highway") &&
                                 !lower.Contains("bike") && !lower.Contains("cycle");
                    var isSubwayTrack = em.HasComponent<Game.Net.SubwayTrack>(e) && !em.HasComponent<Owner>(e);
                    var prev = curve.a.xz;
                    var pieces = ParkingStreetIndex.CurvePieces(curve, 4);
                    for (var i = 1; i <= pieces; i++)
                    {
                        var next = MathUtils.Position(curve, i / (float)pieces).xz;
                        var min = math.min(prev, next) - half;
                        var max = math.max(prev, next) + half;
                        for (var x = (int)math.floor(min.x / Cell); x <= (int)math.floor(max.x / Cell); x++)
                        for (var z = (int)math.floor(min.y / Cell); z <= (int)math.floor(max.y / Cell); z++)
                        {
                            if (!_cells.TryGetValue((x, z), out var list))
                                _cells[(x, z)] = list = new List<Hit>();
                            var hit = new Hit { Edge = e, Name = name, Minor = minor, Street = isStreet, Road = isRoad, SubwayTrack = isSubwayTrack, EdgeA = curve.a.xz, EdgeB = curve.d.xz, A = prev, B = next, Half = half };
                            list.Add(hit);
                            ByEdge[e] = hit;
                        }
                        prev = next;
                    }
                }
            }

            /// <summary>The net edges whose side comes within <paramref name="reach"/> of a point, one hit per edge.</summary>
            public List<Hit> Near(float2 p, float reach)
            {
                var hits = new List<Hit>();
                var seen = new HashSet<Entity>();
                for (var x = (int)math.floor((p.x - reach) / Cell); x <= (int)math.floor((p.x + reach) / Cell); x++)
                for (var z = (int)math.floor((p.y - reach) / Cell); z <= (int)math.floor((p.y + reach) / Cell); z++)
                {
                    if (!_cells.TryGetValue((x, z), out var list))
                        continue;
                    foreach (var s in list)
                        if (!seen.Contains(s.Edge) && !_forgotten.Contains(s.Edge) && ParkingGeometry.DistanceToSegment(p, s.A, s.B) - s.Half < reach)
                        {
                            seen.Add(s.Edge);
                            hits.Add(s);
                        }
                }
                return hits;
            }

            /// <summary>The net edges that come within ServicePathClearance of the footprint (sampled every 4 m), one hit per edge.</summary>
            public List<Hit> Under(Footprint fp)
            {
                var hits = new List<Hit>();
                var seen = new HashSet<Entity>();
                foreach (var (p, _) in fp.Samples(4f, 1f))
                {
                    if (!_cells.TryGetValue(((int)math.floor(p.x / Cell), (int)math.floor(p.y / Cell)), out var list))
                        continue;
                    foreach (var s in list)
                        if (!seen.Contains(s.Edge) && !_forgotten.Contains(s.Edge) && ParkingGeometry.DistanceToSegment(p, s.A, s.B) < s.Half + ServicePathClearance)
                        {
                            seen.Add(s.Edge);
                            hits.Add(s);
                        }
                }
                return hits;
            }
        }
    }
}
