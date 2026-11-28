using System;
using System.Collections.Generic;
using System.Linq;
using Colossal.Mathematics;
using Game.City;
using Game.Common;
using Game.Net;
using Game.Objects;
using Game.Prefabs;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace cs2_osm_importer
{
    /// <summary>
    /// Public transport from OSM (the "Public transport (advanced)" generate option, OsmParser.Transit): stops and
    /// stations placed on the finished streets and tracks, and the lines handed to the city.
    ///
    /// Bus and tram stops (done): the map theme's vanilla stop, placed the way the game's object tool places it
    /// (ObjectToolSystem.SnapSegmentAreas): on the buildable sidewalk area of the street edge nearest the OSM stop,
    /// facing the street, attached to the edge (CreationFlags.Attach, so the stop gets Attached with its curve
    /// position). OSM maps a stop where passengers wait, on the sidewalk of the side the vehicle stops on, so the
    /// nearest sidewalk is the right side. Edges with no sidewalk (motorways, dedicated tram track) take no stop.
    ///
    /// Lines (done for bus and tram): SaveTransitLines writes them to a file (TransitLines) that a city started on the
    /// map turns into transport lines (OsmCityStartSystem.Transit).
    ///
    /// Still to come: train and subway stations, the vanilla station whose platform track lines up with the imported
    /// track, fitted like the service buildings (OsmImportSystem.Services), and their lines.
    /// </summary>
    public partial class OsmImportSystem
    {
        private enum TransitStep { NotStarted, ConnectingYards, PlaceStops, WaitingForApply, Done }

        // Two stops facing the same way are on one curb when they stand less than this apart across it.
        private const float TransitStopSameCurbMeters = 3f;
        // How far behind a tram stop's curb another carriageway's tram street counts as across a median.
        private const float TransitMedianProbeMeters = 4f;
        // Farthest an OSM stop may be from the sidewalk it is placed on (OSM platforms are often drawn a little off).
        private const float TransitStopSnapMeters = 25f;
        // Two OSM stops of one mode closer than this on the same side of a street are one stop (a platform and its
        // pole, or a stop mapped twice).
        private const float TransitStopMinSpacing = 20f;

        private TransitStep _transitStep = TransitStep.NotStarted;
        private int _transitWaitFrames, _transitSettleFrames;
        private readonly List<Entity> _transitDefinitions = new List<Entity>();
        private readonly List<Entity> _generatedTransitEntities = new List<Entity>();
        private readonly HashSet<Entity> _transitPrefabs = new HashSet<Entity>();
        private HashSet<Entity> _transitBaseline = new HashSet<Entity>();
        private readonly HashSet<Entity> _transitStopEdges = new HashSet<Entity>();
        private int _queuedTransitStops;
        // Where each stop went (mode, world position), for matching the OSM lines to them.
        // Facing: the stop's direction, towards the street from its curb (zero for rail stop markers, which serve their own track).
        private readonly List<(OsmTransitMode Mode, float3 Position, float2 Facing)> _placedTransitStops = new List<(OsmTransitMode, float3, float2)>();
        // A line's OSM stop is the placed stop of its mode this close to it, on the side its vehicle drives on.
        private const float TransitLineStopMatchMeters = 40f;
        // Rail: OSM routes list stop positions or platforms anywhere along a platform up to ~200 m long.
        private const float RailLineStopMatchMeters = 150f;

        private void ResetTransitState()
        {
            _transitStep = TransitStep.NotStarted;
            _transitWaitFrames = 0;
            _transitSettleFrames = 0;
            _transitDefinitions.Clear();
            _transitStopEdges.Clear();
            _queuedTransitStops = 0;
            _placedTransitStops.Clear();
        }

        private IEnumerable<Entity> TakeGeneratedTransit()
        {
            var entities = _generatedTransitEntities.Where(e => e != Entity.Null && EntityManager.Exists(e)).ToList();
            _generatedTransitEntities.Clear();
            return entities;
        }

        /// <summary>True while the step has work for a later frame.</summary>
        private bool ProcessTransitStep()
        {
            try
            {
                switch (_transitStep)
                {
                    case TransitStep.NotStarted:
                        _transitStep = TransitStep.Done;
                        var o = _activeGenerateOptions;
                        if (o == null || !o.GenerateTransit || _document == null)
                            return false;
                        Mod.log.Info(OsmParser.TransitSummary(_document));
                        // Yard connections first: they split the imported tracks, and a stop attached to a track edge
                        // that is split afterwards loses it.
                        _transitStep = QueueYardConnections() ? TransitStep.ConnectingYards : TransitStep.PlaceStops;
                        _transitWaitFrames = 0;
                        _transitSettleFrames = 0;
                        return true;

                    case TransitStep.ConnectingYards:
                        _transitWaitFrames++;
                        if (!DefinitionsApplied(_transitDefinitions, ref _transitSettleFrames) && _transitWaitFrames < MaxApplyWaitFrames)
                            return true;
                        TrackYardConnections();
                        DestroyProcessedDefinitions(_transitDefinitions);
                        _transitDefinitions.Clear();
                        _transitStep = TransitStep.PlaceStops;
                        _transitWaitFrames = 0;
                        _transitSettleFrames = 0;
                        return true;

                    case TransitStep.PlaceStops:
                        _transitStep = TransitStep.Done;
                        if (!_activeGenerateOptions.TransitStops || !QueueTransitStops())
                            return false;
                        _transitStep = TransitStep.WaitingForApply;
                        SetStatus(LF("OsmImporter.Status.PlacingTransitStops", "Placing {0} bus and tram stops...", _queuedTransitStops));
                        return true;

                    case TransitStep.WaitingForApply:
                        _transitWaitFrames++;
                        if (!DefinitionsApplied(_transitDefinitions, ref _transitSettleFrames) && _transitWaitFrames < MaxApplyWaitFrames)
                            return true;
                        var built = 0;
                        foreach (var p in _transitPrefabs)
                            foreach (var e in QueryEntitiesWithPrefab(p, ComponentType.ReadOnly<Game.Objects.Transform>()))
                                if (!_transitBaseline.Contains(e))
                                {
                                    _generatedTransitEntities.Add(e);
                                    built++;
                                }
                        HasGeneratedAssets |= built > 0;
                        // The streets rebuild their lanes with the stop on them (the tool's Align update of the parent edge).
                        foreach (var edge in _transitStopEdges)
                            if (EntityManager.Exists(edge) && !EntityManager.HasComponent<Deleted>(edge) && !EntityManager.HasComponent<Updated>(edge))
                                EntityManager.AddComponent<Updated>(edge);
                        int attached = 0, stopData = 0;
                        var samples = new List<string>();
                        foreach (var e in _generatedTransitEntities)
                        {
                            if (EntityManager.HasComponent<Attached>(e) && _transitStopEdges.Contains(EntityManager.GetComponentData<Attached>(e).m_Parent))
                                attached++;
                            if (EntityManager.HasComponent<Game.Routes.TransportStop>(e))
                                stopData++;
                            if (samples.Count < 3)
                            {
                                var p = EntityManager.GetComponentData<Game.Objects.Transform>(e).m_Position;
                                samples.Add($"{e.Index}:{e.Version} at ({p.x:F0}, {p.z:F0})");
                            }
                        }
                        Mod.log.Info($"Transit stops built: {built}/{_queuedTransitStops} (after {_transitWaitFrames} frames) on {_transitStopEdges.Count} edges; " +
                                     $"{attached} attached to their street, {stopData} working transport stops; e.g. {string.Join(", ", samples)}; " +
                                     $"{DestroyProcessedDefinitions(_transitDefinitions)} processed definitions cleared.");
                        if (_activeGenerateOptions.TransitLines)
                            SaveTransitLines();
                        _transitStep = TransitStep.Done;
                        _postStepSettle = true;
                        return true;

                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                Mod.log.Error(ex);
                _transitStep = TransitStep.Done;
                return false;
            }
        }

        // A yard's track end is joined to an imported track of its kind this close by.
        private const float YardConnectionMeters = 150f;
        private readonly List<(float3 From, float3 To)> _yardConnections = new List<(float3, float3)>();
        private Entity _yardConnectionPrefab;

        /// <summary>
        /// Rail and subway yards (the trains' depots, placed by OsmImportSystem.Services where OSM maps one) come with their
        /// own track fan, whose ends a player snaps onto the network. Placed by the importer they stand unconnected ("No
        /// Train Access"), so each open track end of a yard gets a short track to the nearest imported track of its kind:
        /// leaving the yard straight out of the track end and joining the imported track along its direction, so trains
        /// can make the turn. The game splits the imported track at the join. True when any connection was queued.
        /// </summary>
        private bool QueueYardConnections()
        {
            _yardConnections.Clear();
            var yards = _generatedServiceEntities.Where(e => EntityManager.Exists(e) && EntityManager.HasComponent<PrefabRef>(e) &&
                                                            EntityManager.HasBuffer<Game.Net.SubNet>(e) &&
                                                            _prefabSystem.GetPrefabName(EntityManager.GetComponentData<PrefabRef>(e).m_Prefab).StartsWith("SubwayYard", StringComparison.Ordinal))
                .ToList();
            if (yards.Count == 0)
                return false;
            _yardConnectionPrefab = FindPrefabByName("Twoway Subway Track");
            if (_yardConnectionPrefab == Entity.Null)
            {
                Mod.log.Warn("Yard connections: 'Twoway Subway Track' not found; yards left unconnected.");
                return false;
            }

            // Imported subway track (not a building's own) to join.
            var targets = new List<(Entity Edge, Bezier4x3 Curve)>();
            using (var edges = GetCurrentNetEdgeArray(Allocator.Temp))
                foreach (var edge in edges)
                    if (EntityManager.HasComponent<Game.Net.SubwayTrack>(edge) && !EntityManager.HasComponent<Owner>(edge) &&
                        !EntityManager.HasComponent<Deleted>(edge) && EntityManager.HasComponent<Curve>(edge))
                        targets.Add((edge, EntityManager.GetComponentData<Curve>(edge).m_Bezier));

            int queued = 0, noTarget = 0;
            foreach (var yard in yards)
            {
                var subNets = new List<Entity>();
                foreach (var sub in EntityManager.GetBuffer<Game.Net.SubNet>(yard, true))
                    subNets.Add(sub.m_SubNet);
                foreach (var trackEdge in subNets)
                {
                    if (!EntityManager.Exists(trackEdge) || !EntityManager.HasComponent<Game.Net.SubwayTrack>(trackEdge) ||
                        !EntityManager.HasComponent<Edge>(trackEdge) || !EntityManager.HasComponent<Curve>(trackEdge))
                        continue;
                    var e = EntityManager.GetComponentData<Edge>(trackEdge);
                    var curve = EntityManager.GetComponentData<Curve>(trackEdge).m_Bezier;
                    foreach (var (node, atStart) in new[] { (e.m_Start, true), (e.m_End, false) })
                    {
                        // An open end: the node has no other edge.
                        if (!EntityManager.Exists(node) || !EntityManager.HasBuffer<ConnectedEdge>(node) ||
                            EntityManager.GetBuffer<ConnectedEdge>(node, true).Length != 1 || !EntityManager.HasComponent<Game.Net.Node>(node))
                            continue;
                        var from = EntityManager.GetComponentData<Game.Net.Node>(node).m_Position;
                        // Out of the yard: along the track, away from the edge's other end.
                        var outward = math.normalizesafe(atStart ? -MathUtils.StartTangent(curve).xz : MathUtils.EndTangent(curve).xz);
                        // The nearest imported track ahead of the end (not behind it, inside the yard).
                        var best = (Edge: Entity.Null, T: 0f, Distance: float.MaxValue);
                        foreach (var (edge, c) in targets)
                        {
                            var d = MathUtils.Distance(c.xz, from.xz, out var t);
                            if (d < 1f || d > YardConnectionMeters || d >= best.Distance)
                                continue;
                            if (math.dot(MathUtils.Position(c, t).xz - from.xz, outward) < 0f)
                                continue;
                            best = (edge, t, d);
                        }
                        if (best.Edge == Entity.Null)
                        {
                            noTarget++;
                            continue;
                        }
                        var target = targets.First(x => x.Edge == best.Edge).Curve;
                        var to = MathUtils.Position(target, best.T);
                        var along = math.normalizesafe(MathUtils.Tangent(target, best.T).xz);
                        // Join in the direction the connection already heads.
                        if (math.dot(along, to.xz - from.xz) < 0f)
                            along = -along;
                        var length = math.distance(from, to);
                        var startTangent = new float3(outward.x, 0f, outward.y) * (length / 3f);
                        var endTangent = new float3(along.x, 0f, along.y) * (length / 3f);
                        QueueYardConnection(from, node, to, best.Edge, best.T, startTangent, endTangent, length);
                        _yardConnections.Add((from, to));
                        queued++;
                    }
                }
            }
            Mod.log.Info($"Yard connections: {queued} open yard track ends of {yards.Count} subway yards joined to the imported track; " +
                         $"{noTarget} with no imported subway track within {YardConnectionMeters:F0} m ahead of them.");
            return queued > 0;
        }

        private void QueueYardConnection(float3 from, Entity fromNode, float3 to, Entity toEdge, float toCurvePos, float3 startTangent, float3 endTangent, float length)
        {
            var entity = EntityManager.CreateEntity();
            EntityManager.AddComponentData(entity, new CreationDefinition
            {
                m_Prefab = _yardConnectionPrefab,
                m_Flags = CreationFlags.Permanent,
                m_RandomSeed = (int)math.hash(new float4(from.xz, to.xz)),
            });
            EntityManager.AddComponentData(entity, new NetCourse
            {
                m_StartPosition = new CoursePos
                {
                    m_Entity = fromNode, m_Position = from, m_Rotation = quaternion.identity, m_CourseDelta = 0f, m_SplitPosition = 0f,
                    m_Flags = CoursePosFlags.IsFirst, m_ParentMesh = -1,
                },
                m_EndPosition = new CoursePos
                {
                    // On an edge: the game splits it at m_SplitPosition (the curve position) and joins there.
                    m_Entity = toEdge, m_Position = to, m_Rotation = quaternion.identity, m_CourseDelta = 1f, m_SplitPosition = toCurvePos,
                    m_Flags = CoursePosFlags.IsLast, m_ParentMesh = -1,
                },
                m_Curve = new Bezier4x3(from, from + startTangent, to - endTangent, to),
                m_Length = length,
            });
            EntityManager.AddComponentData(entity, new Updated());
            EntityManager.AddComponentData(entity, new OsmImportDefinition { SessionId = _sessionId });
            _transitDefinitions.Add(entity);
        }

        /// <summary>The connections the game built, kept with the generated roads so Delete all removes them.</summary>
        private void TrackYardConnections()
        {
            var found = 0;
            foreach (var e in QueryEntitiesWithPrefab(_yardConnectionPrefab, ComponentType.ReadOnly<Edge>()))
            {
                if (EntityManager.HasComponent<Owner>(e) || !EntityManager.HasComponent<Curve>(e))
                    continue;
                var c = EntityManager.GetComponentData<Curve>(e).m_Bezier;
                if (_yardConnections.Any(x => (math.distance(c.a.xz, x.From.xz) < 1f && math.distance(c.d.xz, x.To.xz) < 1f) ||
                                              (math.distance(c.d.xz, x.From.xz) < 1f && math.distance(c.a.xz, x.To.xz) < 1f)))
                {
                    _generatedEdgeEntities.Add(e);
                    found++;
                }
            }
            Mod.log.Info($"Yard connections built: {found} of {_yardConnections.Count}.");
        }

        /// <summary>Generation ready: how many placed stops lost the street they were attached to (they get no lane, so
        /// every line through them fails to path). Should be none; a later step that splits street edges would cause it.</summary>
        private void LogDetachedTransitStops()
        {
            if (_generatedTransitEntities.Count == 0)
                return;
            var detached = new List<string>();
            foreach (var e in _generatedTransitEntities)
            {
                if (!EntityManager.Exists(e) || EntityManager.HasComponent<Deleted>(e))
                    continue;
                var parent = EntityManager.HasComponent<Attached>(e) ? EntityManager.GetComponentData<Attached>(e).m_Parent : Entity.Null;
                if (parent == Entity.Null || !EntityManager.Exists(parent) || EntityManager.HasComponent<Deleted>(parent))
                {
                    var p = EntityManager.GetComponentData<Game.Objects.Transform>(e).m_Position;
                    detached.Add($"({p.x:F0}, {p.z:F0})");
                }
            }
            if (detached.Count == 0)
                Mod.log.Info($"Transit stops: all {_generatedTransitEntities.Count} still attached to their street at the end of generation.");
            else
                Mod.log.Warn($"Transit stops: {detached.Count} of {_generatedTransitEntities.Count} lost their street after placement " +
                             $"(lines through them cannot path), e.g. {string.Join(", ", detached.Take(10))}.");
        }

        /// <summary>The vanilla stop for a transport type: a net object with TransportStopData, of the map's theme when one fits.</summary>
        private Entity FindStopPrefab(TransportType type)
        {
            var theme = World.GetOrCreateSystemManaged<CityConfigurationSystem>().defaultTheme;
            using var prefabs = GetEntityQuery(ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<TransportStopData>(),
                ComponentType.ReadOnly<NetObjectData>()).ToEntityArray(Allocator.Temp);
            var candidates = new List<(Entity Prefab, string Name, bool Themed)>();
            foreach (var p in prefabs)
            {
                var data = EntityManager.GetComponentData<TransportStopData>(p);
                if (data.m_TransportType != type || !data.m_PassengerTransport)
                    continue;
                var themed = false;
                if (theme != Entity.Null && EntityManager.HasBuffer<ObjectRequirementElement>(p))
                    foreach (var r in EntityManager.GetBuffer<ObjectRequirementElement>(p, true))
                        themed |= r.m_Requirement == theme;
                candidates.Add((p, _prefabSystem.GetPrefabName(p), themed));
            }
            var best = candidates.OrderByDescending(c => c.Themed).ThenBy(c => c.Name, StringComparer.Ordinal).FirstOrDefault();
            if (best.Prefab != Entity.Null)
                Mod.log.Info($"Transit {type} stop prefab: {best.Name} ({(best.Themed ? "map theme" : "no theme match")}; {candidates.Count} candidates).");
            return best.Prefab;
        }

        /// <summary>A place on a street's sidewalk area for a stop: the edge, position and facing, and how far it is from the OSM stop.</summary>
        private struct StopSpot
        {
            public Entity Edge;
            public float3 Position;
            public float2 Direction;
            public float Distance;
            public float Elevation;
        }

        private bool QueueTransitStops()
        {
            var stops = _document.TransitStops.Where(s => !s.IsStation && (s.Mode == OsmTransitMode.Bus || s.Mode == OsmTransitMode.Tram)).ToList();
            var stations = _document.TransitStops.Where(s => s.IsStation && (s.Mode == OsmTransitMode.Train || s.Mode == OsmTransitMode.Subway)).ToList();
            if (stops.Count == 0 && stations.Count == 0)
                return false;

            var prefabByMode = new Dictionary<OsmTransitMode, Entity>
            {
                [OsmTransitMode.Bus] = FindStopPrefab(TransportType.Bus),
                [OsmTransitMode.Tram] = FindStopPrefab(TransportType.Tram),
            };
            var railMarkers = new Dictionary<OsmTransitMode, Entity>
            {
                [OsmTransitMode.Train] = FindPrefabByName(RailStopMarkerNames[OsmTransitMode.Train]),
                [OsmTransitMode.Subway] = FindPrefabByName(RailStopMarkerNames[OsmTransitMode.Subway]),
            };
            _transitPrefabs.Clear();
            foreach (var p in prefabByMode.Values.Concat(railMarkers.Values))
                if (p != Entity.Null)
                    _transitPrefabs.Add(p);
            if (_transitPrefabs.Count == 0)
            {
                Mod.log.Warn("No vanilla stop prefab found; transit stops skipped.");
                return false;
            }
            _transitBaseline = new HashSet<Entity>();
            foreach (var p in _transitPrefabs)
                _transitBaseline.UnionWith(QueryEntitiesWithPrefab(p, ComponentType.ReadOnly<Game.Objects.Transform>()));

            // Street edges with a buildable sidewalk area, on a grid.
            const float cell = 64f;
            var grid = new Dictionary<(int, int), List<Entity>>();
            using (var edges = GetCurrentNetEdgeArray(Allocator.Temp))
            {
                foreach (var edge in edges)
                {
                    if (!EntityManager.HasComponent<EdgeGeometry>(edge) || !EntityManager.HasComponent<Composition>(edge) ||
                        EntityManager.HasComponent<Deleted>(edge))
                        continue;
                    var composition = EntityManager.GetComponentData<Composition>(edge).m_Edge;
                    if (!EntityManager.HasBuffer<NetCompositionArea>(composition))
                        continue;
                    var buildable = false;
                    foreach (var a in EntityManager.GetBuffer<NetCompositionArea>(composition, true))
                        buildable |= (a.m_Flags & NetAreaFlags.Buildable) != 0 && (a.m_Flags & NetAreaFlags.Median) == 0;
                    if (!buildable)
                        continue;
                    var bounds = EntityManager.GetComponentData<EdgeGeometry>(edge).m_Bounds;
                    for (var x = (int)math.floor(bounds.min.x / cell); x <= (int)math.floor(bounds.max.x / cell); x++)
                        for (var z = (int)math.floor(bounds.min.z / cell); z <= (int)math.floor(bounds.max.z / cell); z++)
                        {
                            if (!grid.TryGetValue((x, z), out var list))
                                grid[(x, z)] = list = new List<Entity>();
                            list.Add(edge);
                        }
                }
            }

            bool Serves(Entity edge, OsmTransitMode mode)
            {
                var prefab = EntityManager.GetComponentData<PrefabRef>(edge).m_Prefab;
                if (!EntityManager.HasComponent<NetData>(prefab))
                    return false;
                var layers = EntityManager.GetComponentData<NetData>(prefab).m_ConnectLayers;
                // A lone piece joined to nothing at either end (a street the map edge cut off) can't be reached: a stop
                // on one at Seattle's south edge left route 50 unable to path to it or away from it.
                var ends = EntityManager.GetComponentData<Edge>(edge);
                if (EntityManager.GetBuffer<ConnectedEdge>(ends.m_Start, true).Length <= 1 &&
                    EntityManager.GetBuffer<ConnectedEdge>(ends.m_End, true).Length <= 1)
                    return false;
                if (mode == OsmTransitMode.Tram)
                    return (layers & Layer.TramTrack) != 0;
                if ((layers & Layer.Road) == 0 || !EntityManager.HasComponent<RoadData>(prefab))
                    return false;
                // Buses can't stop on a highway (OSM maps freeway stations such as SR-520's on the motorway itself) or use a
                // pedestrian street (its car lanes are for service vehicles): stops there left whole lines "Pathfind Failed"
                // in Seattle. The stop goes to the nearest ordinary street instead.
                if ((EntityManager.GetComponentData<RoadData>(prefab).m_Flags & Game.Prefabs.RoadFlags.UseHighwayRules) != 0)
                    return false;
                var name = _prefabSystem.GetPrefabName(prefab);
                return name.IndexOf("Pedestrian", StringComparison.OrdinalIgnoreCase) < 0 &&
                       name.IndexOf("Highway", StringComparison.OrdinalIgnoreCase) < 0;
            }

            StopSpot? Nearest(float2 at, OsmTransitMode mode)
            {
                StopSpot? best = null;
                var seen = new HashSet<Entity>();
                var cx = (int)math.floor(at.x / cell);
                var cz = (int)math.floor(at.y / cell);
                for (var x = cx - 1; x <= cx + 1; x++)
                    for (var z = cz - 1; z <= cz + 1; z++)
                    {
                        if (!grid.TryGetValue((x, z), out var list))
                            continue;
                        foreach (var edge in list)
                        {
                            if (!seen.Add(edge) || !Serves(edge, mode))
                                continue;
                            var geometry = EntityManager.GetComponentData<EdgeGeometry>(edge);
                            var composition = EntityManager.GetComponentData<Composition>(edge).m_Edge;
                            var compositionData = EntityManager.GetComponentData<NetCompositionData>(composition);
                            var areas = EntityManager.GetBuffer<NetCompositionArea>(composition, true);
                            foreach (var segment in new[] { geometry.m_Start, geometry.m_End })
                            {
                                for (var i = 0; i < areas.Length; i++)
                                {
                                    var area = areas[i];
                                    if ((area.m_Flags & NetAreaFlags.Buildable) == 0 || (area.m_Flags & NetAreaFlags.Median) != 0)
                                        continue;
                                    // As SnapSegmentAreas: the area's snap line across the segment, facing away from it.
                                    var curve = MathUtils.Lerp(segment.m_Left, segment.m_Right, area.m_SnapPosition.x / compositionData.m_Width + 0.5f);
                                    var distance = MathUtils.Distance(curve.xz, at, out var t);
                                    if (distance > TransitStopSnapMeters || (best.HasValue && distance >= best.Value.Distance))
                                        continue;
                                    var tangent = math.normalizesafe(MathUtils.Tangent(curve, t).xz);
                                    var direction = (area.m_Flags & NetAreaFlags.Invert) != 0 ? MathUtils.Right(tangent) : MathUtils.Left(tangent);
                                    var position = MathUtils.Position(curve, t);
                                    position.y += area.m_Position.y;
                                    var elevation = 0f;
                                    if (EntityManager.HasComponent<Game.Net.Elevation>(edge))
                                        elevation = math.csum(EntityManager.GetComponentData<Game.Net.Elevation>(edge).m_Elevation) * 0.5f;
                                    best = new StopSpot { Edge = edge, Position = position, Direction = direction, Distance = distance, Elevation = elevation };
                                }
                            }
                        }
                    }
                return best;
            }

            // The spot on the street's other sidewalk across from 'spot' (same edge, facing the other way).
            StopSpot? Opposite(StopSpot spot)
            {
                var edge = spot.Edge;
                var geometry = EntityManager.GetComponentData<EdgeGeometry>(edge);
                var composition = EntityManager.GetComponentData<Composition>(edge).m_Edge;
                var compositionData = EntityManager.GetComponentData<NetCompositionData>(composition);
                var areas = EntityManager.GetBuffer<NetCompositionArea>(composition, true);
                StopSpot? best = null;
                foreach (var segment in new[] { geometry.m_Start, geometry.m_End })
                    for (var i = 0; i < areas.Length; i++)
                    {
                        var area = areas[i];
                        if ((area.m_Flags & NetAreaFlags.Buildable) == 0 || (area.m_Flags & NetAreaFlags.Median) != 0)
                            continue;
                        var curve = MathUtils.Lerp(segment.m_Left, segment.m_Right, area.m_SnapPosition.x / compositionData.m_Width + 0.5f);
                        var distance = MathUtils.Distance(curve.xz, spot.Position.xz, out var t);
                        var tangent = math.normalizesafe(MathUtils.Tangent(curve, t).xz);
                        var direction = (area.m_Flags & NetAreaFlags.Invert) != 0 ? MathUtils.Right(tangent) : MathUtils.Left(tangent);
                        if (math.dot(direction, spot.Direction) > -0.5f || (best.HasValue && distance >= best.Value.Distance))
                            continue;
                        var position = MathUtils.Position(curve, t);
                        position.y += area.m_Position.y;
                        best = new StopSpot { Edge = edge, Position = position, Direction = direction, Distance = distance, Elevation = spot.Elevation };
                    }
                return best;
            }

            var placed = new List<(OsmTransitMode Mode, StopSpot Spot)>();
            var mirrored = 0;
            // A placed stop of the mode facing the same way, close along the same curb. One across a median on the other
            // carriageway faces the same way but stands metres off the curb line: it serves other track (it blocked the
            // First Hill streetcar's eastbound stops on South Jackson Street).
            bool SameCurb((OsmTransitMode Mode, StopSpot Spot) p, OsmTransitMode mode, StopSpot spot) =>
                p.Mode == mode && math.dot(p.Spot.Direction, spot.Direction) > 0.5f &&
                math.distancesq(p.Spot.Position.xz, spot.Position.xz) < TransitStopMinSpacing * TransitStopMinSpacing &&
                math.abs(math.dot(p.Spot.Position.xz - spot.Position.xz, spot.Direction)) < TransitStopSameCurbMeters;

            // A tram stop on a street curb that backs onto another carriageway with tram track (a median between the two
            // halves of a divided street). The game joins a stop to the nearest track lane, which there is the other
            // carriageway's, running the other way: South Lake Union's Fairview stops (an OSM platform in the median)
            // served the opposite direction and the line could not path to them.
            bool FacesOtherTramCarriageway(StopSpot spot)
            {
                if (!EntityManager.HasComponent<Road>(spot.Edge))
                    return false;
                var behind = spot.Position.xz - spot.Direction * TransitMedianProbeMeters;
                var cx = (int)math.floor(behind.x / cell);
                var cz = (int)math.floor(behind.y / cell);
                for (var x = cx - 1; x <= cx + 1; x++)
                    for (var z = cz - 1; z <= cz + 1; z++)
                    {
                        if (!grid.TryGetValue((x, z), out var list))
                            continue;
                        foreach (var edge in list)
                        {
                            if (edge == spot.Edge || !EntityManager.HasComponent<Road>(edge) || !Serves(edge, OsmTransitMode.Tram) ||
                                !EntityManager.HasComponent<Upgraded>(edge))
                                continue;
                            var flags = EntityManager.GetComponentData<Upgraded>(edge).m_Flags;
                            if (((flags.m_Left | flags.m_Right) & CompositionFlags.Side.PrimaryTrack) == 0)
                                continue;
                            var width = EntityManager.GetComponentData<NetCompositionData>(EntityManager.GetComponentData<Composition>(edge).m_Edge).m_Width;
                            if (MathUtils.Distance(EntityManager.GetComponentData<Curve>(edge).m_Bezier.xz, behind, out _) < width * 0.5f)
                                return true;
                        }
                    }
                return false;
            }
            int noPrefab = 0, noStreet = 0, duplicate = 0, median = 0;
            foreach (var stop in stops)
            {
                var prefab = prefabByMode[stop.Mode];
                if (prefab == Entity.Null)
                {
                    noPrefab++;
                    continue;
                }
                if (!(Nearest(stop.Position, stop.Mode) is StopSpot spot))
                {
                    noStreet++;
                    continue;
                }
                var medianOnly = false;
                if (stop.Mode == OsmTransitMode.Tram && FacesOtherTramCarriageway(spot))
                {
                    if (Opposite(spot) is StopSpot outer && !FacesOtherTramCarriageway(outer))
                    {
                        spot = outer;
                        medianOnly = true;
                        median++;
                    }
                }
                // Same side of the same street (facing the same way) and close: already there.
                if (placed.Any(p => SameCurb(p, stop.Mode, spot)))
                {
                    duplicate++;
                    continue;
                }
                placed.Add((stop.Mode, spot));
                _placedTransitStops.Add((stop.Mode, spot.Position, spot.Direction));
                QueueTransitStop(prefab, spot, (int)(stop.Id & 0x7FFFFFFF));

                // A tram stop serves the track on its own side of the street. Streetcar stops are often mapped as one
                // platform in the middle of the street or between two carriageways (South Jackson Street), so the side
                // nearest the platform can be the other direction's: the First Hill streetcar's eastbound stops served
                // the westbound track, and the line could not path. The stop across the street is placed as well; each
                // direction of a line takes the one on its driving side (SaveTransitLines).
                // A stop moved off a median curb is not mirrored back onto it.
                if (stop.Mode == OsmTransitMode.Tram && !medianOnly &&
                    Opposite(spot) is StopSpot other && !FacesOtherTramCarriageway(other) && !placed.Any(p => SameCurb(p, stop.Mode, other)))
                {
                    placed.Add((stop.Mode, other));
                    _placedTransitStops.Add((stop.Mode, other.Position, other.Direction));
                    QueueTransitStop(prefab, other, (int)((stop.Id + 1) & 0x7FFFFFFF));
                    mirrored++;
                }
            }

            Mod.log.Info($"Transit stops: {placed.Count} of {stops.Count} OSM bus and tram stops queued " +
                         $"({placed.Count(p => p.Mode == OsmTransitMode.Bus)} bus, {placed.Count(p => p.Mode == OsmTransitMode.Tram)} tram); " +
                         $"{noStreet} with no street sidewalk within {TransitStopSnapMeters:F0} m, {duplicate} duplicates, {noPrefab} with no prefab; " +
                         $"{mirrored} tram stops also placed across the street for the other direction, {median} moved off a median to the outer curb.");
            QueueRailStops(stations, railMarkers);
            return _queuedTransitStops > 0;
        }

        /// <summary>
        /// The OSM bus and tram lines as loops through the placed stops, saved for the city (TransitLines). The directions
        /// of a line (its route_master, or the routes sharing its ref) make one loop: out along one, back along the other.
        /// A line mapped one way only runs back through the same stops in reverse, which picks the stops across the street.
        /// Each OSM stop becomes the placed stop nearest to it on the side the vehicle drives on; stops with none
        /// (outside the built area) are left out, and a line needs two.
        /// </summary>
        private void SaveTransitLines()
        {
            var leftHand = World.GetOrCreateSystemManaged<CityConfigurationSystem>().leftHandTraffic;
            var groups = _document.TransitRoutes
                .GroupBy(r => r.MasterId != 0
                    ? $"m{r.MasterId}"
                    : $"r{(int)r.Mode}:{(r.Ref.Length > 0 ? r.Ref : r.Name.Length > 0 ? r.Name : r.Id.ToString())}");
            var lines = new List<TransitLineRecord>();
            int tooFew = 0, groupsCount = 0;
            foreach (var group in groups)
            {
                groupsCount++;
                var directions = group.OrderByDescending(r => r.Stops.Count).Take(2).ToList();
                var first = directions[0];
                var loop = new List<float2>(first.Stops);
                if (directions.Count > 1)
                    loop.AddRange(directions[1].Stops);
                else
                    for (var i = first.Stops.Count - 2; i >= 1; i--)
                        loop.Add(first.Stops[i]);

                var matched = new List<float3>();
                var matchMeters = first.Mode == OsmTransitMode.Train || first.Mode == OsmTransitMode.Subway ? RailLineStopMatchMeters : TransitLineStopMatchMeters;
                for (var i = 0; i < loop.Count; i++)
                {
                    var at = loop[i];
                    var travel = math.normalizesafe(loop[(i + 1) % loop.Count] - loop[(i - 1 + loop.Count) % loop.Count]);
                    var driveSide = new float2(travel.y, -travel.x) * (leftHand ? -1f : 1f);
                    float3? best = null;
                    var bestScore = float.MaxValue;
                    foreach (var (mode, position, facing) in _placedTransitStops)
                    {
                        if (mode != first.Mode)
                            continue;
                        var offset = position.xz - at;
                        var distance = math.length(offset);
                        if (distance > matchMeters)
                            continue;
                        // A street stop serves the lane by its own curb: one facing towards the driving side stands on the far curb and
                        // serves the other direction. (Judged by where it stands from the OSM stop, a stop on the median curb of the right
                        // carriageway looked right: the First Hill streetcar's eastbound stops on South Jackson Street, whose
                        // platforms are mapped between the carriageways, took the westbound track.) Rail markers: by position.
                        var wrongSide = math.lengthsq(facing) > 0f ? math.dot(facing, driveSide) > 0.3f : math.dot(offset, driveSide) < -2f;
                        var score = distance + (wrongSide ? matchMeters : 0f);
                        if (score < bestScore)
                        {
                            bestScore = score;
                            best = position;
                        }
                    }
                    if (best is float3 b && (matched.Count == 0 || math.distancesq(matched[matched.Count - 1], b) > 1f))
                        matched.Add(b);
                }
                while (matched.Count > 1 && math.distancesq(matched[0], matched[matched.Count - 1]) <= 1f)
                    matched.RemoveAt(matched.Count - 1);
                if (matched.Select(m => ((int)math.round(m.x), (int)math.round(m.z))).Distinct().Count() < 2)
                {
                    tooFew++;
                    continue;
                }
                var name = first.Name.Length > 0 ? first.Name : first.Ref;
                var record = new TransitLineRecord
                {
                    Mode = first.Mode,
                    Ref = first.Ref,
                    Name = name,
                    Color = TransitLines.ParseColour(group.Select(r => r.Colour).FirstOrDefault(c => c.Length > 0), first.Ref + name),
                };
                record.Stops.AddRange(matched);
                lines.Add(record);
            }

            if (lines.Count == 0)
            {
                Mod.log.Info($"Transit lines: none of the {groupsCount} OSM lines has two placed stops; no line file written.");
                return;
            }
            try
            {
                var file = TransitLines.Save(lines);
                Mod.log.Info($"Transit lines: {lines.Count} of {groupsCount} OSM lines saved for the city " +
                             $"({string.Join(", ", lines.GroupBy(l => l.Mode).Select(g => $"{g.Count()} {g.Key}"))}; " +
                             $"{lines.Sum(l => l.Stops.Count)} stops; {tooFew} with fewer than two placed stops) to {file}.");
            }
            catch (Exception ex)
            {
                Mod.log.Warn($"Transit lines could not be saved: {ex.Message}");
            }
        }

        // The game's own invisible stop markers, which station assets attach to their tracks. Light rail runs on subway
        // track (prefab-mappings.json), so its stations take the subway marker.
        private static readonly Dictionary<OsmTransitMode, string> RailStopMarkerNames = new Dictionary<OsmTransitMode, string>
        {
            [OsmTransitMode.Train] = "Integrated Passenger Train Stop",
            [OsmTransitMode.Subway] = "Integrated Subway Stop - Side",
        };
        // An OSM station node or area middle can stand this far from its tracks (big stations, platforms between).
        private const float RailStationTrackMeters = 120f;
        // The second track of a station: within this of the first stop, roughly parallel, and a separate edge.
        private const float RailStationPairMeters = 20f;

        /// <summary>
        /// A rail stop at each OSM train and subway (light rail) station: the stop marker on the nearest imported track of
        /// the station's kind, and one on the nearest parallel track beside it (the other direction), each attached to its
        /// track edge at the point closest to the station. No station building is placed: the imported track is the station.
        /// </summary>
        private void QueueRailStops(List<OsmTransitStop> stations, Dictionary<OsmTransitMode, Entity> markers)
        {
            if (stations.Count == 0)
                return;
            const float cell = 128f;
            var grid = new Dictionary<(int, int), List<(Entity Edge, OsmTransitMode Mode)>>();
            using (var edges = GetCurrentNetEdgeArray(Allocator.Temp))
            {
                foreach (var edge in edges)
                {
                    if (EntityManager.HasComponent<Deleted>(edge) || !EntityManager.HasComponent<Curve>(edge))
                        continue;
                    OsmTransitMode mode;
                    if (EntityManager.HasComponent<Game.Net.TrainTrack>(edge))
                        mode = OsmTransitMode.Train;
                    else if (EntityManager.HasComponent<Game.Net.SubwayTrack>(edge))
                        mode = OsmTransitMode.Subway;
                    else
                        continue;
                    var bezier = EntityManager.GetComponentData<Curve>(edge).m_Bezier;
                    var bounds = MathUtils.Bounds(bezier.xz);
                    for (var x = (int)math.floor(bounds.min.x / cell); x <= (int)math.floor(bounds.max.x / cell); x++)
                        for (var z = (int)math.floor(bounds.min.y / cell); z <= (int)math.floor(bounds.max.y / cell); z++)
                        {
                            if (!grid.TryGetValue((x, z), out var list))
                                grid[(x, z)] = list = new List<(Entity, OsmTransitMode)>();
                            list.Add((edge, mode));
                        }
                }
            }

            // Every track edge of the mode near a point, nearest first, with the closest point and the track direction there.
            List<(Entity Edge, float3 Point, float2 Tangent, float Distance)> Near(float2 at, OsmTransitMode mode, float radius)
            {
                var result = new List<(Entity Edge, float3 Point, float2 Tangent, float Distance)>();
                var seen = new HashSet<Entity>();
                var r = (int)math.ceil(radius / cell);
                var cx = (int)math.floor(at.x / cell);
                var cz = (int)math.floor(at.y / cell);
                for (var x = cx - r; x <= cx + r; x++)
                    for (var z = cz - r; z <= cz + r; z++)
                    {
                        if (!grid.TryGetValue((x, z), out var list))
                            continue;
                        foreach (var (edge, m) in list)
                        {
                            if (m != mode || !seen.Add(edge))
                                continue;
                            var bezier = EntityManager.GetComponentData<Curve>(edge).m_Bezier;
                            var d = MathUtils.Distance(bezier.xz, at, out var t);
                            if (d <= radius)
                                result.Add((edge, MathUtils.Position(bezier, t), math.normalizesafe(MathUtils.Tangent(bezier, t).xz), d));
                        }
                    }
                result.Sort((a, b) => a.Distance.CompareTo(b.Distance));
                return result;
            }

            int placed = 0, noTrack = 0, single = 0, noMarker = 0;
            foreach (var station in stations)
            {
                var marker = markers.TryGetValue(station.Mode, out var mk) ? mk : Entity.Null;
                if (marker == Entity.Null)
                {
                    noMarker++;
                    continue;
                }
                var near = Near(station.Position, station.Mode, RailStationTrackMeters);
                if (near.Count == 0)
                {
                    noTrack++;
                    continue;
                }
                var first = near[0];
                var stopsHere = new List<(Entity Edge, float3 Point, float2 Tangent)> { (first.Edge, first.Point, first.Tangent) };
                foreach (var candidate in near.Skip(1))
                {
                    // The other track: its point closest to the first stop, beside it (not further along the same track).
                    var bezier = EntityManager.GetComponentData<Curve>(candidate.Edge).m_Bezier;
                    var d = MathUtils.Distance(bezier.xz, first.Point.xz, out var t);
                    var tangent = math.normalizesafe(MathUtils.Tangent(bezier, t).xz);
                    if (d < 2f || d > RailStationPairMeters || math.abs(math.dot(tangent, first.Tangent)) < 0.9f)
                        continue;
                    stopsHere.Add((candidate.Edge, MathUtils.Position(bezier, t), tangent));
                    break;
                }
                if (stopsHere.Count == 1)
                    single++;
                foreach (var (edge, point, tangent) in stopsHere)
                {
                    var elevation = EntityManager.HasComponent<Game.Net.Elevation>(edge)
                        ? math.csum(EntityManager.GetComponentData<Game.Net.Elevation>(edge).m_Elevation) * 0.5f
                        : 0f;
                    QueueTransitStop(marker, new StopSpot { Edge = edge, Position = point, Direction = MathUtils.Left(tangent), Elevation = elevation },
                        (int)(station.Id & 0x7FFFFFFF));
                    _placedTransitStops.Add((station.Mode, point, float2.zero));
                }
                placed++;
            }
            Mod.log.Info($"Rail stops: {placed} of {stations.Count} OSM train and subway/light rail stations given stop markers " +
                         $"({single} on a single track); {noTrack} with no imported track of their kind within {RailStationTrackMeters:F0} m, {noMarker} with no marker prefab.");
        }

        private void QueueTransitStop(Entity prefab, StopSpot spot, int seed)
        {
            var rotation = ToolUtils.CalculateRotation(spot.Direction);
            var entity = EntityManager.CreateEntity();
            EntityManager.AddComponentData(entity, new CreationDefinition
            {
                m_Prefab = prefab,
                m_Attached = spot.Edge,
                m_Flags = CreationFlags.Permanent | CreationFlags.Attach,
                m_RandomSeed = seed,
            });
            EntityManager.AddComponentData(entity, new ObjectDefinition
            {
                m_Position = spot.Position,
                m_Rotation = rotation,
                m_LocalPosition = spot.Position,
                m_LocalRotation = rotation,
                m_Scale = new float3(1f),
                m_Intensity = 1f,
                m_Probability = 100,
                // As the tool: an object on an elevated or lowered street sits on the street's mesh at its elevation.
                m_ParentMesh = EntityManager.HasComponent<Game.Net.Elevation>(spot.Edge) ? 0 : -1,
                m_Elevation = spot.Elevation,
                m_PrefabSubIndex = -1,
            });
            EntityManager.AddComponentData(entity, new Updated());
            _transitDefinitions.Add(entity);
            _transitStopEdges.Add(spot.Edge);
            _queuedTransitStops++;
        }
    }
}
