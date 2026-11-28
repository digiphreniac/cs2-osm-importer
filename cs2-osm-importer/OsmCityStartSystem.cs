using System;
using Colossal.Serialization.Entities;
using Game;
using Game.Buildings;
using Game.Common;
using Game.Net;
using Game.Tools;
using Unity.Collections;
using Unity.Entities;

namespace cs2_osm_importer
{
    /// <summary>
    /// When a new city starts from a map, buildings placed in the editor (the importer's parking garages and parks) come
    /// in without their road link (Building.m_RoadEdge) until something updates them, so they show "No Road Access" and
    /// citizens cannot reach them. Marking them Updated once lets the game's RoadConnectionSystem connect them again
    /// (verified in game, 1.6.2f1).
    /// Junctions come in with their lanes as saved, and those lack the crosswalk lanes the junction's composition
    /// calls for: in a new city from an imported Seattle map, pedestrians on Capitol Hill could reach 9% of the area's
    /// walkways (85% in the editor on the same map), and a 4-way junction had no crosswalk lane until something updated
    /// it. Every network node joining two or more edges is marked Updated once too, so the game rebuilds its lanes.
    /// </summary>
    public partial class OsmCityStartSystem : GameSystemBase
    {
        private EntityQuery _unconnectedBuildings;
        private EntityQuery _networkNodes;
        // Right at load completion the roads are not ready to take building connections yet; a refresh then is lost.
        private const int RefreshDelayFrames = 180;
        private int _framesUntilRefresh = -1;

        protected override void OnCreate()
        {
            base.OnCreate();
            _unconnectedBuildings = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Building>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Updated>() }
            });
            _networkNodes = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Node>(), ComponentType.ReadOnly<ConnectedEdge>(), ComponentType.ReadOnly<SubLane>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Updated>() }
            });
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            _framesUntilRefresh = mode == GameMode.Game && purpose == Purpose.NewGame ? RefreshDelayFrames : -1;
            // New or loaded city: the water network setting applies to either (the game does not save the flag).
            _framesUntilWaterFlow = mode == GameMode.Game ? WaterFlowDelayFrames : -1;
        }

        // The pipe network is built a few seconds into a city; the flag is set once the city has its street edges.
        private const int WaterFlowDelayFrames = 120;
        private const int FasterWaterNetworkEdges = 50000;
        private int _framesUntilWaterFlow = -1;

        private void ApplyWaterNetworkSetting()
        {
            try
            {
                var system = World.GetExistingSystemManaged<Game.Simulation.WaterPipeFlowSystem>();
                if (system == null)
                    return;
                using var edges = GetEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Curve>() },
                    None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
                }).ToEntityArray(Allocator.Temp);
                var faster = (Mod.Settings?.FasterWaterNetwork ?? true) && edges.Length >= FasterWaterNetworkEdges;
                if (system.fluidFlowEnabled == faster)
                {
                    system.fluidFlowEnabled = !faster;
                    Mod.log.Info(faster
                        ? $"Water network: pipe pollution flow turned off ({edges.Length} street edges): the setting Faster water network is on."
                        : $"Water network: pipe pollution flow turned on ({edges.Length} street edges).");
                }
            }
            catch (Exception ex)
            {
                Mod.log.Error(ex);
            }
        }

        protected override void OnUpdate()
        {
            if (_framesUntilWaterFlow >= 0 && --_framesUntilWaterFlow <= 0)
            {
                _framesUntilWaterFlow = -1;
                ApplyWaterNetworkSetting();
            }
            if (_framesUntilTramRebuild >= 0 && --_framesUntilTramRebuild <= 0)
            {
                _framesUntilTramRebuild = -1;
                StartTramLaneRebuild();
            }
            if (_framesUntilTramRestore >= 0 && --_framesUntilTramRestore <= 0)
            {
                _framesUntilTramRestore = -1;
                RestoreTramEdges();
            }
            if (_framesUntilZoning >= 0 && --_framesUntilZoning <= 0)
            {
                _framesUntilZoning = -1;
                FindSavedZoning();
            }
            if (_framesUntilZoningAfterUnlock >= 0 && --_framesUntilZoningAfterUnlock <= 0)
            {
                _framesUntilZoningAfterUnlock = -1;
                ApplyPendingZoning();
            }
            if (_framesUntilAccessRecheck >= 0 && --_framesUntilAccessRecheck <= 0)
            {
                _framesUntilAccessRecheck = -1;
                RecheckAccessWarnings();
                _framesUntilParkCleanup = ParkCleanupDelayFrames;
            }
            if (_framesUntilParkCleanup >= 0 && --_framesUntilParkCleanup <= 0)
            {
                _framesUntilParkCleanup = -1;
                RemoveUnreachableParkBuildings();
            }
            if (_framesUntilTransitLines >= 0 && --_framesUntilTransitLines <= 0)
            {
                _framesUntilTransitLines = -1;
                CreateSavedTransitLines();
            }
            if (_framesUntilLineCheck >= 0 && --_framesUntilLineCheck <= 0)
            {
                _framesUntilLineCheck = -1;
                ReportUnroutedLines();
            }
            if (_framesUntilRefresh < 0 || --_framesUntilRefresh > 0)
                return;
            _framesUntilRefresh = -1;
            using var buildings = _unconnectedBuildings.ToEntityArray(Allocator.Temp);
            var touched = 0;
            foreach (var e in buildings)
            {
                if (EntityManager.GetComponentData<Building>(e).m_RoadEdge != Entity.Null)
                    continue;
                EntityManager.AddComponent<Updated>(e);
                touched++;
            }
            if (touched > 0)
                Mod.log.Info($"New city: refreshed {touched} map buildings without a road link so the game reconnects them.");
            using var nodes = _networkNodes.ToEntityArray(Allocator.Temp);
            var nodesTouched = 0;
            foreach (var n in nodes)
            {
                if (EntityManager.GetBuffer<ConnectedEdge>(n, true).Length < 2)
                    continue;
                EntityManager.AddComponent<Updated>(n);
                nodesTouched++;
            }
            if (nodesTouched > 0)
                Mod.log.Info($"New city: refreshed {nodesTouched} network junctions so the game rebuilds their lanes (crosswalks were missing).");
            _tramPass = 0;
            _framesUntilTramRebuild = TramRebuildDelayFrames;
            _framesUntilZoning = ZoningDelayFrames;
            _framesUntilAccessRecheck = AccessRecheckDelayFrames;
            _framesUntilTransitLines = TransitLinesDelayFrames;
        }

        // The junction refresh above rebuilds lanes while the game's connection check (ConnectionWarningSystem) looks at
        // the buildings next to them, so a building can get "No Pedestrian Access" or "No Car Access" from a moment when
        // the street's lanes were half rebuilt. The check only runs again for a building whose own lanes change, so the
        // icon stays (a parking garage in the Seattle city carried 216 until it was marked Updated; a fresh one beside it
        // never got one). A few seconds after the refresh, buildings that still carry such an icon are marked Updated
        // once: a real fault comes back, a stale warning goes.
        private const int AccessRecheckDelayFrames = 900;
        private int _framesUntilAccessRecheck = -1;

        private void RecheckAccessWarnings()
        {
            try
            {
                var prefabs = World.GetOrCreateSystemManaged<Game.Prefabs.PrefabSystem>();
                using var buildings = GetEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<Game.Notifications.IconElement>() },
                    None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Updated>() }
                }).ToEntityArray(Allocator.Temp);
                var touched = 0;
                foreach (var e in buildings)
                {
                    var icons = EntityManager.GetBuffer<Game.Notifications.IconElement>(e, true);
                    var stale = false;
                    for (var i = 0; i < icons.Length && !stale; i++)
                    {
                        var icon = icons[i].m_Icon;
                        if (icon == Entity.Null || !EntityManager.HasComponent<Game.Prefabs.PrefabRef>(icon))
                            continue;
                        var name = prefabs.GetPrefabName(EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(icon).m_Prefab);
                        stale = name != null && name.StartsWith("No ", StringComparison.Ordinal) && name.EndsWith(" Access", StringComparison.Ordinal);
                    }
                    if (!stale)
                        continue;
                    EntityManager.AddComponent<Updated>(e);
                    touched++;
                }
                if (touched > 0)
                    Mod.log.Info($"New city: {touched} buildings with an access warning marked Updated so the game checks their connections again.");
            }
            catch (Exception ex)
            {
                Mod.log.Error(ex);
            }
        }

        // A few vanilla pocket parks come out of an import with "No Pedestrian Access" that marking them Updated does not
        // clear (3 of 17 PocketPark01 in the six-area Seattle city; the cause was not found: distance to the street,
        // height, road type and the park's own lanes all match the parks that work). Nobody can walk to such a park, so it
        // gives no leisure and still costs upkeep; once the re-check above has had time to run, park buildings that still
        // carry the icon are deleted. The grass and trees of the OSM park stay. Only CityPark and PocketPark buildings:
        // an unreachable service building stays as a visible warning.
        private const int ParkCleanupDelayFrames = 900;
        private int _framesUntilParkCleanup = -1;

        private void RemoveUnreachableParkBuildings()
        {
            try
            {
                var prefabs = World.GetOrCreateSystemManaged<Game.Prefabs.PrefabSystem>();
                using var buildings = GetEntityQuery(new EntityQueryDesc
                {
                    All = new[] { ComponentType.ReadOnly<Building>(), ComponentType.ReadOnly<Game.Notifications.IconElement>(), ComponentType.ReadOnly<Game.Objects.Transform>() },
                    None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Updated>() }
                }).ToEntityArray(Allocator.Temp);
                var removed = new System.Collections.Generic.List<Entity>();
                var places = new System.Collections.Generic.List<string>();
                foreach (var e in buildings)
                {
                    if (!EntityManager.HasComponent<Game.Prefabs.PrefabRef>(e))
                        continue;
                    var prefabName = prefabs.GetPrefabName(EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(e).m_Prefab);
                    if (prefabName == null || !(prefabName.StartsWith("PocketPark", StringComparison.Ordinal) || prefabName.StartsWith("CityPark", StringComparison.Ordinal)))
                        continue;
                    var icons = EntityManager.GetBuffer<Game.Notifications.IconElement>(e, true);
                    var noPedestrianAccess = false;
                    for (var i = 0; i < icons.Length && !noPedestrianAccess; i++)
                    {
                        var icon = icons[i].m_Icon;
                        if (icon == Entity.Null || !EntityManager.HasComponent<Game.Prefabs.PrefabRef>(icon))
                            continue;
                        noPedestrianAccess = prefabs.GetPrefabName(EntityManager.GetComponentData<Game.Prefabs.PrefabRef>(icon).m_Prefab) == "No Pedestrian Access";
                    }
                    if (!noPedestrianAccess)
                        continue;
                    removed.Add(e);
                    var p = EntityManager.GetComponentData<Game.Objects.Transform>(e).m_Position;
                    places.Add($"{prefabName} ({p.x:F0}, {p.z:F0})");
                }
                if (removed.Count == 0)
                    return;
                using (var array = new NativeArray<Entity>(removed.ToArray(), Allocator.Temp))
                {
                    EntityManager.AddComponent<Deleted>(array);
                    EntityManager.AddComponent<Updated>(array);
                }
                Mod.log.Info($"New city: {removed.Count} park buildings removed that nobody could walk to (\"No Pedestrian Access\" after the re-check): {string.Join(", ", places)}.");
            }
            catch (Exception ex)
            {
                Mod.log.Error(ex);
            }
        }

        // Street tram edges come in from the map with lanes the game's pathfinder cannot route a tram along at some
        // junctions (on Broadway in Seattle the tram lanes kept ForbidPassing and MergingLane flags from when the edge was
        // built; marking the edge Updated keeps them). A real change of the edge's composition rebuilds them: verified in
        // game by adding bike lanes and taking them off again. Taking the tram track itself off and back does not work
        // (it left every junction without tram lanes), so the bike-lane flag is flipped for a few frames and restored.
        private const int TramRestoreFrames = 120;
        private readonly System.Collections.Generic.List<(Entity Edge, Upgraded Original)> _tramEdges = new System.Collections.Generic.List<(Entity Edge, Upgraded Original)>();
        private int _framesUntilTramRestore = -1;
        // The street tram lane rebuild waits this long after the junction refresh. Started in the same frame, on a full
        // Seattle map (195,600 junctions refreshed) it left track lanes unjoined at plain joins between two tram edges on
        // South Jackson Street, cutting the First Hill streetcar; the same flip a moment later joined them.
        private const int TramRebuildDelayFrames = 600;
        private int _framesUntilTramRebuild = -1;

        // The rebuild runs in two passes, neighbouring tram edges in different ones: flipped together, two edges meeting
        // at a plain join often came back with track lanes that did not meet there (13 such joins on South Jackson Street
        // in a full Seattle map); flipping one edge while its neighbour stays put joined them every time.
        private const int TramRebuildPasses = 2;
        private const int TramPassGapFrames = 60;
        private int _tramPass;
        private readonly System.Collections.Generic.Dictionary<Entity, int> _tramEdgePass = new System.Collections.Generic.Dictionary<Entity, int>();

        // Colours the street tram edges so that edges meeting at a node get different passes where possible (a walk along
        // each chain of tram edges alternates; junctions with more legs take what they get).
        private void AssignTramPasses(System.Collections.Generic.List<Entity> tramEdges)
        {
            _tramEdgePass.Clear();
            var set = new System.Collections.Generic.HashSet<Entity>(tramEdges);
            foreach (var start in tramEdges)
            {
                if (_tramEdgePass.ContainsKey(start))
                    continue;
                _tramEdgePass[start] = 0;
                var queue = new System.Collections.Generic.Queue<Entity>();
                queue.Enqueue(start);
                while (queue.Count > 0)
                {
                    var e = queue.Dequeue();
                    var edge = EntityManager.GetComponentData<Edge>(e);
                    foreach (var node in new[] { edge.m_Start, edge.m_End })
                    {
                        if (!EntityManager.HasBuffer<ConnectedEdge>(node))
                            continue;
                        foreach (var c in EntityManager.GetBuffer<ConnectedEdge>(node, true))
                        {
                            if (c.m_Edge == e || !set.Contains(c.m_Edge) || _tramEdgePass.ContainsKey(c.m_Edge))
                                continue;
                            _tramEdgePass[c.m_Edge] = 1 - _tramEdgePass[e];
                            queue.Enqueue(c.m_Edge);
                        }
                    }
                }
            }
        }

        private void StartTramLaneRebuild()
        {
            const Game.Prefabs.CompositionFlags.Side track = Game.Prefabs.CompositionFlags.Side.PrimaryTrack;
            const Game.Prefabs.CompositionFlags.Side bike = Game.Prefabs.CompositionFlags.Side.SecondaryLane;
            using var edges = GetEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Edge>(), ComponentType.ReadOnly<Upgraded>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() }
            }).ToEntityArray(Allocator.Temp);
            var tram = new System.Collections.Generic.List<Entity>();
            foreach (var e in edges)
            {
                var flags = EntityManager.GetComponentData<Upgraded>(e).m_Flags;
                if (((flags.m_Left | flags.m_Right) & track) != 0)
                    tram.Add(e);
            }
            if (_tramPass == 0)
                AssignTramPasses(tram);
            _tramEdges.Clear();
            foreach (var e in tram)
            {
                if (_tramEdgePass.TryGetValue(e, out var pass) && pass != _tramPass)
                    continue;
                var up = EntityManager.GetComponentData<Upgraded>(e);
                // Restored without bike lanes: with both on a road the game's pathfinder finds no tram route along it
                // (OsmImportSystem.ApplyRoadServiceUpgrades leaves them off). Seven South Jackson Street edges in a full
                // Seattle map still had both and cut the First Hill streetcar; this also mends maps saved like that.
                var restored = up;
                restored.m_Flags.m_Left &= ~bike;
                restored.m_Flags.m_Right &= ~bike;
                _tramEdges.Add((e, restored));
                up.m_Flags.m_Left ^= bike;
                up.m_Flags.m_Right ^= bike;
                EntityManager.SetComponentData(e, up);
                MarkEdgeAndNodesUpdated(e);
            }
            _framesUntilTramRestore = _tramEdges.Count > 0 ? TramRestoreFrames : -1;
        }

        private void RestoreTramEdges()
        {
            var restored = 0;
            foreach (var (e, original) in _tramEdges)
            {
                if (!EntityManager.Exists(e) || EntityManager.HasComponent<Deleted>(e) || !EntityManager.HasComponent<Upgraded>(e))
                    continue;
                EntityManager.SetComponentData(e, original);
                MarkEdgeAndNodesUpdated(e);
                restored++;
            }
            _tramEdges.Clear();
            Mod.log.Info($"New city: rebuilt the lanes of {restored} street tram edges so trams can be routed along them (pass {_tramPass + 1} of {TramRebuildPasses}).");
            if (++_tramPass < TramRebuildPasses)
                _framesUntilTramRebuild = TramPassGapFrames;
            else
                _tramPass = 0;
        }

        private void MarkEdgeAndNodesUpdated(Entity e)
        {
            var edge = EntityManager.GetComponentData<Edge>(e);
            foreach (var t in new[] { e, edge.m_Start, edge.m_End })
                if (EntityManager.Exists(t) && !EntityManager.HasComponent<Updated>(t))
                    EntityManager.AddComponent<Updated>(t);
        }
    }
}
