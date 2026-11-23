using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Mathematics;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Game.Tools;
using Unity.Entities;
using Unity.Mathematics;
using ObjectTransform = Game.Objects.Transform;

namespace cs2_osm_importer
{
    /// <summary>
    /// Electricity and water for the generated city, the way CS2 can carry them (verified in game, bridge utility_test):
    ///  - CS2 streets carry the low voltage and the water and sewage pipes themselves; OSM barely maps distribution lines
    ///    and mains anyway.
    ///  - Power: each OSM substation a transmission line reaches becomes a transformer station fronting a street (placed
    ///    like the service buildings: inside the substation's fence, else over it without covering the buildings around),
    ///    and the OSM transmission lines (OsmParser.Power) become high-voltage lines (cables: ground cables). A line end
    ///    in a substation is joined to its transformer's high-voltage marker node; where no transformer fits, the line ends
    ///    there meet at the substation's centre, so the power still passes on. A line leaving the map ends past the edge,
    ///    where the game makes an electricity outside connection the city imports power through.
    ///  - Water: a combined pipe runs from each street that leaves the map out past the edge beside it, where the game
    ///    makes a water outside connection (fresh water in, sewage out). Without such a street, the street node nearest
    ///    each map side gets one.
    /// </summary>
    public partial class OsmImportSystem
    {
        private enum UtilityStep { NotStarted, WaitingForTransformers, WaitingForNets, Done }

        private const string HighVoltageLinePrefabName = "High-voltage Line";
        private const string HighVoltageCablePrefabName = "High-voltage Ground Cable";
        private const string UtilityPipePrefabName = "Combined Large Pipe";
        private static readonly string[] TransformerPrefabNames = { "TransformerStation01", "TransformerStation02" };
        // A line end this close to a substation's outline belongs to it.
        private const float SubstationReach = OsmParser.SubstationReachMeters;
        // Longest single line or pipe course; longer spans are split.
        private const float UtilityMaxCourseMeters = 150f;
        // A pipe beside a street leaving the map ends this far to the side of the street's end.
        private const float PipeBesideStreetMeters = 12f;

        private UtilityStep _utilityStep = UtilityStep.NotStarted;
        private int _utilityWaitFrames, _utilitySettleFrames;
        private readonly List<Entity> _utilityDefinitions = new List<Entity>();
        private readonly List<(OsmSubstation Substation, Entity Prefab, float2 Center)> _placedTransformers = new List<(OsmSubstation, Entity, float2)>();
        private readonly List<Entity> _generatedUtilityObjects = new List<Entity>();
        private readonly List<Entity> _generatedUtilityEdges = new List<Entity>();
        private HashSet<Entity> _utilityBaselineEdges = new HashSet<Entity>();
        private HashSet<Entity> _utilityBaselineTransformers = new HashSet<Entity>();
        private Entity _hvLinePrefab, _hvCablePrefab, _pipePrefab;
        private readonly List<Entity> _transformerPrefabs = new List<Entity>();
        private int _queuedLineCourses, _queuedPipes, _joinedLineEnds;

        private void ResetUtilityState()
        {
            _utilityStep = UtilityStep.NotStarted;
            _utilityWaitFrames = 0;
            _utilitySettleFrames = 0;
            _utilityDefinitions.Clear();
            _placedTransformers.Clear();
        }

        private IEnumerable<Entity> TakeGeneratedUtilityObjects()
        {
            var entities = _generatedUtilityObjects.Where(e => e != Entity.Null && EntityManager.Exists(e)).ToList();
            _generatedUtilityObjects.Clear();
            return entities;
        }

        private IEnumerable<Entity> TakeGeneratedUtilityEdges()
        {
            var entities = _generatedUtilityEdges.Where(e => e != Entity.Null && EntityManager.Exists(e)).ToList();
            _generatedUtilityEdges.Clear();
            return entities;
        }

        /// <summary>One step per call. True while the utility work needs more frames.</summary>
        private bool ProcessUtilityStep()
        {
            try
            {
                switch (_utilityStep)
                {
                    case UtilityStep.NotStarted:
                        _utilityStep = UtilityStep.Done;
                        if (!(_activeGenerateOptions?.GenerateUtilities ?? false) || _document == null)
                            return false;
                        if (!LoadUtilityPrefabs())
                            return false;
                        SetStatus(L("OsmImporter.Status.BuildingUtilities", "Building power lines and water pipes..."));
                        QueueTransformers();
                        _utilityStep = UtilityStep.WaitingForTransformers;
                        _utilityWaitFrames = 0;
                        _utilitySettleFrames = 0;
                        return true;

                    case UtilityStep.WaitingForTransformers:
                        _utilityWaitFrames++;
                        if (_utilityDefinitions.Count > 0 && !DefinitionsApplied(_utilityDefinitions, ref _utilitySettleFrames) && _utilityWaitFrames < MaxApplyWaitFrames)
                            return true;
                        DestroyProcessedDefinitions(_utilityDefinitions);
                        _utilityDefinitions.Clear();
                        QueueUtilityNets();
                        _utilityStep = UtilityStep.WaitingForNets;
                        _utilityWaitFrames = 0;
                        _utilitySettleFrames = 0;
                        return true;

                    case UtilityStep.WaitingForNets:
                        _utilityWaitFrames++;
                        if (_utilityDefinitions.Count > 0 && !DefinitionsApplied(_utilityDefinitions, ref _utilitySettleFrames) && _utilityWaitFrames < MaxApplyWaitFrames)
                            return true;
                        TrackGeneratedUtilities();
                        DestroyProcessedDefinitions(_utilityDefinitions);
                        _utilityStep = UtilityStep.Done;
                        _postStepSettle = true;
                        return true;

                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                Mod.log.Error(ex);
                _utilityStep = UtilityStep.Done;
                return false;
            }
        }

        private bool LoadUtilityPrefabs()
        {
            _hvLinePrefab = FindPrefabByName(HighVoltageLinePrefabName);
            _hvCablePrefab = FindPrefabByName(HighVoltageCablePrefabName);
            _pipePrefab = FindPrefabByName(UtilityPipePrefabName);
            _transformerPrefabs.Clear();
            foreach (var name in TransformerPrefabNames)
            {
                var p = FindPrefabByName(name);
                if (p != Entity.Null && EntityManager.HasComponent<ObjectGeometryData>(p))
                    _transformerPrefabs.Add(p);
            }
            if (_hvLinePrefab == Entity.Null || _pipePrefab == Entity.Null || _transformerPrefabs.Count == 0)
            {
                Mod.log.Warn($"Utilities skipped: prefab missing (line={_hvLinePrefab != Entity.Null}, pipe={_pipePrefab != Entity.Null}, transformers={_transformerPrefabs.Count}).");
                return false;
            }
            if (_hvCablePrefab == Entity.Null)
                _hvCablePrefab = _hvLinePrefab;

            _utilityBaselineEdges = new HashSet<Entity>();
            foreach (var p in new[] { _hvLinePrefab, _hvCablePrefab, _pipePrefab })
                _utilityBaselineEdges.UnionWith(QueryEntitiesWithPrefab(p, ComponentType.ReadOnly<Edge>()));
            _utilityBaselineTransformers = new HashSet<Entity>();
            foreach (var p in _transformerPrefabs)
                _utilityBaselineTransformers.UnionWith(QueryEntitiesWithPrefab(p, ComponentType.ReadOnly<ObjectTransform>()));
            return true;
        }

        /// <summary>A transformer station at each substation, largest that fits, placed like the service buildings.</summary>
        private void QueueTransformers()
        {
            _placedTransformers.Clear();
            if (_document.Substations.Count == 0)
                return;
            var candidates = _transformerPrefabs
                .Select(p => (Prefab: p, Size: EntityManager.GetComponentData<ObjectGeometryData>(p).m_Size.xz))
                .OrderByDescending(x => x.Size.x * x.Size.y).ToList();
            var ctx = NewPlacementContext();
            var skipped = new Dictionary<string, int>();
            var lineEnds = _document.PowerLines.SelectMany(l => new[] { l.Points[0], l.Points[l.Points.Count - 1] }).ToList();
            var withoutLines = 0;
            foreach (var s in _document.Substations.OrderByDescending(s => ParkingGeometry.SignedArea(s.Ring)))
            {
                // A transformer no line reaches would stand unpowered ("Powerline Not Connected").
                if (!lineEnds.Any(p => NearSubstation(s, p)))
                {
                    withoutLines++;
                    continue;
                }
                var area = new OsmServiceArea { Id = s.Id, Name = s.Name, IsSite = !s.IsPoint };
                area.Ring.AddRange(s.Ring);
                var prefab = PlaceOnSite(ctx, area, candidates, out var reason, out var footprint);
                if (prefab == Entity.Null && area.IsSite)
                {
                    // Too small inside the fence: over the substation, keeping off the buildings around it.
                    var over = new OsmServiceArea { Id = s.Id, Name = s.Name, IsSite = false };
                    over.Ring.AddRange(s.Ring);
                    over.Obstacles.AddRange(BuildingsNear(ParkingGeometry.Centroid(s.Ring), 200f));
                    prefab = PlaceOnSite(ctx, over, candidates, out var reason2, out footprint);
                    if (prefab == Entity.Null)
                        reason += "; over it: " + reason2;
                }
                if (prefab == Entity.Null)
                {
                    var key = reason.IndexOf(" (", StringComparison.Ordinal) is var cut && cut > 0 ? reason.Substring(0, cut) : reason;
                    skipped[key] = skipped.TryGetValue(key, out var n) ? n + 1 : 1;
                    Mod.log.Info($"Substation '{s.Name}' ({s.Id}) at ({ParkingGeometry.Centroid(s.Ring).x:F0}, {ParkingGeometry.Centroid(s.Ring).y:F0}): no transformer station, {reason}.");
                    continue;
                }
                _placedTransformers.Add((s, prefab, footprint.Center));
            }
            // A few dozen at most: deleted and queued in this frame.
            ApplyPlannedDeletes(ctx);
            QueuePlannedBuildings(ctx, 0, ctx.Buildings.Count, _utilityDefinitions);
            Mod.log.Info($"Utilities: {_placedTransformers.Count} of {_document.Substations.Count} substations get a transformer station ({withoutLines} reached by no line skipped); " +
                         $"not placed: {(skipped.Count == 0 ? "none" : string.Join(", ", skipped.Select(x => $"{x.Key} {x.Value}")))}.");
        }

        private static bool NearSubstation(OsmSubstation s, float2 p) =>
            ParkingGeometry.Contains(s.Ring, p) || ParkingGeometry.DistanceToRing(s.Ring, p) <= SubstationReach;

        /// <summary>OSM building outlines (from the zoning read) with their centroid within <paramref name="radius"/>.</summary>
        private List<List<float2>> BuildingsNear(float2 p, float radius)
        {
            var result = new List<List<float2>>();
            foreach (var z in _document.ZoneAreas)
                if (z.IsBuilding && math.distance(ParkingGeometry.Centroid(z.Ring), p) <= radius)
                    result.Add(z.Ring);
            return result;
        }

        /// <summary>The high-voltage marker node of the transformer built at a placed footprint, or Entity.Null.</summary>
        private Entity FindTransformerMarker(Entity prefab, float2 center, out float3 position)
        {
            position = default;
            foreach (var e in QueryEntitiesWithPrefab(prefab, ComponentType.ReadOnly<ObjectTransform>()))
            {
                if (_utilityBaselineTransformers.Contains(e) || math.distance(EntityManager.GetComponentData<ObjectTransform>(e).m_Position.xz, center) > 2f)
                    continue;
                _generatedUtilityObjects.Add(e);
                if (!EntityManager.HasBuffer<Game.Net.SubNet>(e))
                    return Entity.Null;
                foreach (var sn in EntityManager.GetBuffer<Game.Net.SubNet>(e, true))
                {
                    var n = sn.m_SubNet;
                    if (EntityManager.HasComponent<Edge>(n) || !EntityManager.HasComponent<Node>(n))
                        continue;
                    if (_prefabSystem.GetPrefabName(EntityManager.GetComponentData<PrefabRef>(n).m_Prefab).StartsWith("High-voltage", StringComparison.Ordinal))
                    {
                        position = EntityManager.GetComponentData<Node>(n).m_Position;
                        return n;
                    }
                }
                return Entity.Null;
            }
            return Entity.Null;
        }

        private void QueueUtilityNets()
        {
            // Transformers built: their high-voltage marker nodes.
            var markers = new List<(OsmSubstation Substation, Entity Node, float3 Position)>();
            foreach (var (s, prefab, center) in _placedTransformers)
            {
                var node = FindTransformerMarker(prefab, center, out var pos);
                if (node != Entity.Null)
                    markers.Add((s, node, pos));
            }

            // A line end in a substation goes on to its transformer's marker; in one without a transformer, to the
            // substation's centre, where the other lines ending there meet it.
            var joinedSubstations = new HashSet<OsmSubstation>(markers.Select(m => m.Substation));
            (Entity Node, float3 Position)? MarkerAt(float2 p)
            {
                foreach (var m in markers)
                    if (NearSubstation(m.Substation, p))
                        return (m.Node, m.Position);
                foreach (var s in _document.Substations)
                    if (!joinedSubstations.Contains(s) && NearSubstation(s, p))
                        return (Entity.Null, Lift(ParkingGeometry.Centroid(s.Ring)));
                return null;
            }

            // Lines: every piece in one frame (shared tower positions join, see the course merge notes), each end in a
            // substation joined to its transformer's marker.
            _queuedLineCourses = 0;
            _joinedLineEnds = 0;
            var edgeEnds = 0;
            foreach (var line in _document.PowerLines)
            {
                var prefab = line.Cable ? _hvCablePrefab : _hvLinePrefab;
                var points = line.Points.Select(p => Lift(p)).ToList();
                var startMarker = MarkerAt(line.Points[0]);
                var endMarker = MarkerAt(line.Points[line.Points.Count - 1]);
                Entity startEntity = Entity.Null, endEntity = Entity.Null;
                if (startMarker.HasValue && math.distance(startMarker.Value.Position.xz, points[0].xz) >= 0.5f)
                {
                    points.Insert(0, startMarker.Value.Position);
                    startEntity = startMarker.Value.Node;
                    if (startEntity != Entity.Null)
                        _joinedLineEnds++;
                }
                if (endMarker.HasValue && math.distance(endMarker.Value.Position.xz, points[points.Count - 1].xz) >= 0.5f &&
                    (!startMarker.HasValue || math.distance(endMarker.Value.Position.xz, startMarker.Value.Position.xz) >= 0.5f || line.Points.Count > 2))
                {
                    points.Add(endMarker.Value.Position);
                    endEntity = endMarker.Value.Node;
                    if (endEntity != Entity.Null)
                        _joinedLineEnds++;
                }
                edgeEnds += new[] { line.Points[0], line.Points[line.Points.Count - 1] }.Count(p => math.max(math.abs(p.x), math.abs(p.y)) > 7160f);
                QueueUtilityChain(prefab, points, startEntity, endEntity);
            }

            // Pipes: beside every street (that carries pipes) leaving the map; else from the street node nearest each side.
            _queuedPipes = 0;
            var pipedSides = new HashSet<int>();
            var pipeLimit = _activeGenerateOptions?.MaxWaterConnections ?? -1;
            // One candidate per street leaving the map, by map side; the pipes are then taken a side at a time so a
            // limit spreads them round the map instead of taking the first streets found.
            var pipeCandidates = new List<(Entity Inner, float3 InnerPos, float2 End, int Side)>[4];
            for (var i = 0; i < 4; i++)
                pipeCandidates[i] = new List<(Entity, float3, float2, int)>();
            foreach (var node in QueryEntities(ComponentType.ReadOnly<Game.Net.OutsideConnection>(), ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<ConnectedEdge>()))
            {
                foreach (var ce in EntityManager.GetBuffer<ConnectedEdge>(node, true))
                {
                    var edgeEntity = ce.m_Edge;
                    if (!EntityManager.HasComponent<Edge>(edgeEntity) || EntityManager.HasComponent<Owner>(edgeEntity))
                        continue;
                    var prefab = EntityManager.GetComponentData<PrefabRef>(edgeEntity).m_Prefab;
                    if (!EntityManager.HasComponent<WaterPipeConnectionData>(prefab) || !EntityManager.HasComponent<RoadData>(prefab))
                        continue;
                    var edge = EntityManager.GetComponentData<Edge>(edgeEntity);
                    var inner = edge.m_Start == node ? edge.m_End : edge.m_Start;
                    var innerPos = EntityManager.GetComponentData<Node>(inner).m_Position;
                    var outerPos = EntityManager.GetComponentData<Node>(node).m_Position;
                    var dir = math.normalizesafe(outerPos.xz - innerPos.xz);
                    var side = new float2(dir.y, -dir.x);
                    var end = outerPos.xz + side * PipeBesideStreetMeters;
                    var mapSide = MapSide(outerPos.xz);
                    pipeCandidates[mapSide].Add((inner, innerPos, end, mapSide));
                    break;
                }
            }
            for (var round = 0; pipeLimit != 0; round++)
            {
                var any = false;
                foreach (var sideCandidates in pipeCandidates)
                {
                    if (round >= sideCandidates.Count)
                        continue;
                    any = true;
                    if (pipeLimit >= 0 && _queuedPipes >= pipeLimit)
                        break;
                    var c = sideCandidates[round];
                    QueueUtilityChain(_pipePrefab, new List<float3> { c.InnerPos, Lift(c.End) }, c.Inner, Entity.Null);
                    _queuedPipes++;
                    pipedSides.Add(c.Side);
                }
                if (!any || (pipeLimit >= 0 && _queuedPipes >= pipeLimit))
                    break;
            }
            if (_queuedPipes == 0 && pipeLimit != 0)
                QueueSidePipes(pipedSides, pipeLimit);

            Mod.log.Info($"Utilities: {_document.PowerLines.Count} power lines queued as {_queuedLineCourses} courses " +
                         $"({_joinedLineEnds} ends joined to {markers.Count} transformer stations, {edgeEnds} ends at the map edge); " +
                         $"{_queuedPipes} water pipes to the map edge.");
        }

        /// <summary>0..3: the map side (west, east, south, north) a point is nearest to.</summary>
        private static int MapSide(float2 p)
        {
            if (math.abs(p.x) >= math.abs(p.y))
                return p.x < 0f ? 0 : 1;
            return p.y < 0f ? 2 : 3;
        }

        /// <summary>For each map side without a pipe: a pipe from the street node nearest that side straight out past the edge.</summary>
        private void QueueSidePipes(HashSet<int> pipedSides, int pipeLimit)
        {
            var best = new (Entity Node, float3 Position, float Gap)[4];
            for (var i = 0; i < 4; i++)
                best[i] = (Entity.Null, default, float.MaxValue);
            foreach (var node in QueryEntities(ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<ConnectedEdge>(), ComponentType.ReadOnly<PrefabRef>()))
            {
                if (EntityManager.HasComponent<Owner>(node) || EntityManager.HasComponent<Deleted>(node))
                    continue;
                var prefab = EntityManager.GetComponentData<PrefabRef>(node).m_Prefab;
                if (!EntityManager.HasComponent<WaterPipeConnectionData>(prefab) || !EntityManager.HasComponent<RoadData>(prefab))
                    continue;
                var p = EntityManager.GetComponentData<Node>(node).m_Position;
                var gaps = new[] { p.x + PlayableHalfSize, PlayableHalfSize - p.x, p.z + PlayableHalfSize, PlayableHalfSize - p.z };
                for (var side = 0; side < 4; side++)
                    if (gaps[side] < best[side].Gap)
                        best[side] = (node, p, gaps[side]);
            }
            for (var side = 0; side < 4; side++)
            {
                if (pipedSides.Contains(side) || best[side].Node == Entity.Null)
                    continue;
                if (pipeLimit >= 0 && _queuedPipes >= pipeLimit)
                    break;
                var p = best[side].Position;
                var end = side switch
                {
                    0 => new float2(-PlayableHalfSize - 2f, p.z),
                    1 => new float2(PlayableHalfSize - 1.5f, p.z),
                    2 => new float2(p.x, -PlayableHalfSize - 2f),
                    _ => new float2(p.x, PlayableHalfSize - 1.5f),
                };
                QueueUtilityChain(_pipePrefab, new List<float3> { p, Lift(end) }, best[side].Node, Entity.Null);
                _queuedPipes++;
            }
        }

        // The game's map edge is at -7168 / +7164.5 (OsmParser.PlayableArea); a pipe ends just past it.
        private const float PlayableHalfSize = OsmParser.PlayableHalfSizeMeters;

        /// <summary>Courses along the points (spans over UtilityMaxCourseMeters split), the ends attached to the given nodes.</summary>
        private void QueueUtilityChain(Entity prefab, List<float3> points, Entity startEntity, Entity endEntity)
        {
            var chain = new List<float3> { points[0] };
            for (var i = 1; i < points.Count; i++)
            {
                var a = points[i - 1];
                var b = points[i];
                var pieces = math.max(1, (int)math.ceil(math.distance(a.xz, b.xz) / UtilityMaxCourseMeters));
                for (var k = 1; k <= pieces; k++)
                {
                    var p = math.lerp(a, b, k / (float)pieces);
                    if (k < pieces)
                        p = Lift(p.xz);
                    if (math.distance(p.xz, chain[chain.Count - 1].xz) >= 0.5f)
                        chain.Add(p);
                }
            }
            for (var i = 1; i < chain.Count; i++)
            {
                var course = CreateUtilityCourse(prefab, chain[i - 1], chain[i], i == 1 ? startEntity : Entity.Null, i == chain.Count - 1 ? endEntity : Entity.Null,
                    i == 1, i == chain.Count - 1);
                _utilityDefinitions.Add(course);
                if (prefab != _pipePrefab)
                    _queuedLineCourses++;
            }
        }

        private Entity CreateUtilityCourse(Entity prefab, float3 start, float3 end, Entity startEntity, Entity endEntity, bool first, bool last)
        {
            var tangent = (end - start) / 3f;
            var entity = EntityManager.CreateEntity();
            EntityManager.AddComponentData(entity, new CreationDefinition
            {
                m_Prefab = prefab,
                m_Flags = CreationFlags.Permanent,
                m_RandomSeed = (int)math.hash(new float4(start.xz, end.xz))
            });
            EntityManager.AddComponentData(entity, new NetCourse
            {
                m_StartPosition = new CoursePos
                {
                    m_Entity = startEntity, m_Position = start, m_Rotation = quaternion.identity, m_CourseDelta = 0f, m_SplitPosition = 0f,
                    m_Flags = first ? CoursePosFlags.IsFirst : 0, m_ParentMesh = -1
                },
                m_EndPosition = new CoursePos
                {
                    m_Entity = endEntity, m_Position = end, m_Rotation = quaternion.identity, m_CourseDelta = 1f, m_SplitPosition = 1f,
                    m_Flags = last ? CoursePosFlags.IsLast : 0, m_ParentMesh = -1
                },
                m_Curve = new Bezier4x3(start, start + tangent, end - tangent, end),
                m_Length = math.distance(start, end)
            });
            EntityManager.AddComponentData(entity, new Updated());
            EntityManager.AddComponentData(entity, new OsmImportDefinition { SessionId = _sessionId });
            return entity;
        }

        private void TrackGeneratedUtilities()
        {
            int lines = 0, pipes = 0;
            foreach (var p in new[] { _hvLinePrefab, _hvCablePrefab, _pipePrefab }.Distinct())
                foreach (var e in QueryEntitiesWithPrefab(p, ComponentType.ReadOnly<Edge>()))
                    if (!_utilityBaselineEdges.Contains(e) && !EntityManager.HasComponent<Owner>(e))
                    {
                        _generatedUtilityEdges.Add(e);
                        if (p == _pipePrefab) pipes++;
                        else lines++;
                    }
            int elec = 0, water = 0;
            foreach (var _ in QueryEntities(ComponentType.ReadOnly<Game.Objects.ElectricityOutsideConnection>()))
                elec++;
            foreach (var _ in QueryEntities(ComponentType.ReadOnly<Game.Objects.WaterPipeOutsideConnection>()))
                water++;
            HasGeneratedAssets |= lines + pipes + _generatedUtilityObjects.Count > 0;
            Mod.log.Info($"Utilities built: {_generatedUtilityObjects.Count} transformer stations, {lines} power line and {pipes} pipe edges " +
                         $"(after {_utilityWaitFrames} frames); the map has {elec} electricity and {water} water outside connections.");
        }
    }
}
