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
    /// Still to come:
    ///   - Train and subway stations: the vanilla station whose platform track lines up with the imported track,
    ///     fitted like the service buildings (OsmImportSystem.Services).
    ///   - Lines: a map does not carry transport lines, so Generate writes the OSM lines (their stops in order) to a
    ///     file beside the zoning file (ZoneCells), and a city started on the map creates them (OsmCityStartSystem).
    /// </summary>
    public partial class OsmImportSystem
    {
        private enum TransitStep { NotStarted, WaitingForApply, Done }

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

        private void ResetTransitState()
        {
            _transitStep = TransitStep.NotStarted;
            _transitWaitFrames = 0;
            _transitSettleFrames = 0;
            _transitDefinitions.Clear();
            _transitStopEdges.Clear();
            _queuedTransitStops = 0;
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
                        if (o.TransitLines)
                            Mod.log.Info("Transit lines are not created yet (they need the stations and the city-start step).");
                        if (!o.TransitStops || !QueueTransitStops())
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
            if (stops.Count == 0)
                return false;

            var prefabByMode = new Dictionary<OsmTransitMode, Entity>
            {
                [OsmTransitMode.Bus] = FindStopPrefab(TransportType.Bus),
                [OsmTransitMode.Tram] = FindStopPrefab(TransportType.Tram),
            };
            _transitPrefabs.Clear();
            foreach (var p in prefabByMode.Values)
                if (p != Entity.Null)
                    _transitPrefabs.Add(p);
            if (_transitPrefabs.Count == 0)
            {
                Mod.log.Warn("No vanilla bus or tram stop prefab found; transit stops skipped.");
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
                return mode == OsmTransitMode.Tram ? (layers & Layer.TramTrack) != 0 : (layers & Layer.Road) != 0;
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

            var placed = new List<(OsmTransitMode Mode, StopSpot Spot)>();
            int noPrefab = 0, noStreet = 0, duplicate = 0;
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
                // Same side of the same street (facing the same way) and close: already there.
                if (placed.Any(p => p.Mode == stop.Mode && math.dot(p.Spot.Direction, spot.Direction) > 0.5f &&
                                    math.distancesq(p.Spot.Position.xz, spot.Position.xz) < TransitStopMinSpacing * TransitStopMinSpacing))
                {
                    duplicate++;
                    continue;
                }
                placed.Add((stop.Mode, spot));
                QueueTransitStop(prefab, spot, (int)(stop.Id & 0x7FFFFFFF));
            }

            Mod.log.Info($"Transit stops: {placed.Count} of {stops.Count} OSM bus and tram stops queued " +
                         $"({placed.Count(p => p.Mode == OsmTransitMode.Bus)} bus, {placed.Count(p => p.Mode == OsmTransitMode.Tram)} tram); " +
                         $"{noStreet} with no street sidewalk within {TransitStopSnapMeters:F0} m, {duplicate} duplicates, {noPrefab} with no prefab.");
            return _queuedTransitStops > 0;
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
