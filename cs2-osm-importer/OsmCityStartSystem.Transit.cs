using System;
using System.Collections.Generic;
using System.Linq;
using Game.Common;
using Game.Prefabs;
using Game.Routes;
using Game.Tools;
using Game.UI;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace cs2_osm_importer
{
    /// <summary>
    /// A new city creates the OSM bus and tram lines Generate saved (TransitLines): the newest line file whose stops this
    /// map has. Each line is created as the route tool creates one (a line prefab CreationDefinition with a colour and a
    /// closed list of waypoints, each connected to its stop) and made permanent by a tool apply
    /// (OsmImportToolSystem.RunAndApply), then named after its OSM line.
    ///
    /// Lines need a depot to get vehicles: without a bus or tram depot in the city they stay empty.
    /// </summary>
    public partial class OsmCityStartSystem
    {
        // After the junction refresh, once the stops' lanes are rebuilt, and after the street tram lane rebuild
        // (TramRebuildDelayFrames, then two passes of TramRestoreFrames) so the tram lines path along the rebuilt lanes.
        private const int TransitLinesDelayFrames = 1200;
        // A line's stop is the placed stop this close to the position Generate saved.
        private const float TransitStopFindMeters = 3f;
        // A file is this map's when this share of its stops is found.
        private const float TransitMinMatch = 0.8f;
        private int _framesUntilTransitLines = -1;
        private readonly List<Entity> _transitLineDefinitions = new List<Entity>();

        // Some time after the lines are created, once their stop-to-stop paths are found, lines with a leg that has no
        // path are logged. The usual cause is a streetcar line that ends in the street: real double-ended streetcars
        // reverse on street track, but CS2 trams only reverse at the dead end of a separate tram track, so the legs
        // that turn back at that end have no path. The importer builds no turnaround of its own (it would be track the
        // city does not have, on land beside the street); when the player builds one, the game re-paths every tram line
        // (RoutePathSystem re-paths segments of the type of any lanes a tool applies) and the line starts working.
        private const int LineCheckDelayFrames = 1800;
        private int _framesUntilLineCheck = -1;
        private readonly List<(Entity Route, OsmTransitMode Mode, string Label)> _createdLines = new List<(Entity, OsmTransitMode, string)>();

        private void ReportUnroutedLines()
        {
            try
            {
                var broken = 0;
                foreach (var (route, mode, label) in _createdLines)
                {
                    if (!EntityManager.Exists(route) || !EntityManager.HasBuffer<RouteSegment>(route))
                        continue;
                    var segments = EntityManager.GetBuffer<RouteSegment>(route, true);
                    var failed = new List<int>();
                    for (var i = 0; i < segments.Length; i++)
                    {
                        var s = segments[i].m_Segment;
                        if (!EntityManager.HasComponent<Game.Pathfind.PathInformation>(s))
                            continue;
                        if (EntityManager.HasComponent<Game.Pathfind.PathOwner>(s) &&
                            (EntityManager.GetComponentData<Game.Pathfind.PathOwner>(s).m_State & Game.Pathfind.PathFlags.Pending) != 0)
                            continue;
                        if (EntityManager.GetComponentData<Game.Pathfind.PathInformation>(s).m_Distance < 0f)
                            failed.Add(i);
                    }
                    if (failed.Count == 0)
                        continue;
                    broken++;
                    var legs = string.Join(", ", failed.Select(i => $"stop {i + 1} to {(i + 1) % segments.Length + 1}"));
                    var hint = mode == OsmTransitMode.Tram
                        ? " If the line ends in the street, its trams cannot turn there: CS2 trams only reverse at the end of a separate tram track. Build a turning loop or a short dead-end tram track at that end and the line re-routes by itself."
                        : "";
                    Mod.log.Info($"New city: {mode} line '{label}' has no route for {failed.Count} of its {segments.Length} legs ({legs}); those stops show as unreachable.{hint}");
                }
                if (broken == 0)
                    Mod.log.Info($"New city: all {_createdLines.Count} transit lines have a route between every pair of stops.");
            }
            catch (Exception ex)
            {
                Mod.log.Error(ex);
            }
            finally
            {
                _createdLines.Clear();
            }
        }

        // Line names wait for the UI phase (OsmImporterUISystem): NameSystem.SetCustomName records a command on the
        // end-of-frame barrier, which refuses new command buffers during the tool update the lines are created in.
        internal static readonly List<(Entity Route, string Name)> PendingLineNames = new List<(Entity, string)>();

        internal static void ApplyPendingLineNames(EntityManager entityManager, NameSystem nameSystem)
        {
            foreach (var (route, name) in PendingLineNames)
                if (entityManager.Exists(route))
                    nameSystem.SetCustomName(route, name);
            PendingLineNames.Clear();
        }


        private Dictionary<OsmTransitMode, List<(Entity Stop, float3 Position)>> IndexTransitStops()
        {
            var result = new Dictionary<OsmTransitMode, List<(Entity, float3)>>();
            using var query = EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Game.Routes.TransportStop>(), ComponentType.ReadOnly<Game.Objects.Transform>(), ComponentType.ReadOnly<PrefabRef>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            using var stops = query.ToEntityArray(Allocator.Temp);
            foreach (var stop in stops)
            {
                var prefab = EntityManager.GetComponentData<PrefabRef>(stop).m_Prefab;
                if (!EntityManager.HasComponent<TransportStopData>(prefab))
                    continue;
                OsmTransitMode mode;
                switch (EntityManager.GetComponentData<TransportStopData>(prefab).m_TransportType)
                {
                    case TransportType.Bus: mode = OsmTransitMode.Bus; break;
                    case TransportType.Tram: mode = OsmTransitMode.Tram; break;
                    case TransportType.Train: mode = OsmTransitMode.Train; break;
                    case TransportType.Subway: mode = OsmTransitMode.Subway; break;
                    default: continue;
                }
                if (!result.TryGetValue(mode, out var list))
                    result[mode] = list = new List<(Entity, float3)>();
                list.Add((stop, EntityManager.GetComponentData<Game.Objects.Transform>(stop).m_Position));
            }
            return result;
        }

        private static Entity FindStop(Dictionary<OsmTransitMode, List<(Entity Stop, float3 Position)>> index, OsmTransitMode mode, float3 at)
        {
            if (!index.TryGetValue(mode, out var list))
                return Entity.Null;
            var best = Entity.Null;
            var bestDistance = TransitStopFindMeters * TransitStopFindMeters;
            foreach (var (stop, position) in list)
            {
                var d = math.distancesq(position.xz, at.xz);
                if (d <= bestDistance)
                {
                    bestDistance = d;
                    best = stop;
                }
            }
            return best;
        }

        private Entity FindLinePrefab(TransportType type)
        {
            var prefabSystem = World.GetOrCreateSystemManaged<PrefabSystem>();
            using var query = EntityManager.CreateEntityQuery(ComponentType.ReadOnly<PrefabData>(), ComponentType.ReadOnly<TransportLineData>(),
                ComponentType.ReadOnly<RouteData>());
            using var prefabs = query.ToEntityArray(Allocator.Temp);
            return prefabs
                .Where(p =>
                {
                    var data = EntityManager.GetComponentData<TransportLineData>(p);
                    return data.m_TransportType == type && data.m_PassengerTransport;
                })
                .OrderBy(p => prefabSystem.GetPrefabName(p), StringComparer.Ordinal)
                .FirstOrDefault();
        }

        private void CreateSavedTransitLines()
        {
            try
            {
                var files = TransitLines.Files();
                if (files.Count == 0)
                    return;
                var index = IndexTransitStops();
                if (index.Count == 0)
                    return;

                List<TransitLineRecord> lines = null;
                string fileName = null;
                foreach (var file in files)
                {
                    var candidate = TransitLines.Load(file);
                    if (candidate == null || candidate.Count == 0)
                        continue;
                    var all = candidate.SelectMany(l => l.Stops.Select(s => (l.Mode, s))).ToList();
                    var found = all.Count(x => FindStop(index, x.Mode, x.s) != Entity.Null);
                    if (found < all.Count * TransitMinMatch)
                        continue;
                    lines = candidate;
                    fileName = System.IO.Path.GetFileName(file);
                    break;
                }
                if (lines == null)
                {
                    Mod.log.Info($"New city: none of the {files.Count} transit line files from Generate matches this map's stops; no lines created.");
                    return;
                }

                var prefabs = new Dictionary<OsmTransitMode, Entity>
                {
                    [OsmTransitMode.Bus] = FindLinePrefab(TransportType.Bus),
                    [OsmTransitMode.Tram] = FindLinePrefab(TransportType.Tram),
                    [OsmTransitMode.Train] = FindLinePrefab(TransportType.Train),
                    [OsmTransitMode.Subway] = FindLinePrefab(TransportType.Subway),
                };

                // Built here, created inside the tool's update (definitions must come from the active tool's frame).
                var planned = new List<(TransitLineRecord Line, Entity Prefab, List<(Entity Stop, float3 Position)> Stops)>();
                foreach (var line in lines)
                {
                    if (!prefabs.TryGetValue(line.Mode, out var prefab) || prefab == Entity.Null)
                        continue;
                    var stops = new List<(Entity, float3)>();
                    foreach (var s in line.Stops)
                    {
                        var stop = FindStop(index, line.Mode, s);
                        if (stop != Entity.Null && (stops.Count == 0 || stops[stops.Count - 1].Item1 != stop))
                            stops.Add((stop, EntityManager.GetComponentData<Game.Objects.Transform>(stop).m_Position));
                    }
                    if (stops.Count > 1 && stops[0].Item1 == stops[stops.Count - 1].Item1)
                        stops.RemoveAt(stops.Count - 1);
                    if (stops.Select(x => x.Item1).Distinct().Count() >= 2)
                        planned.Add((line, prefab, stops));
                }
                if (planned.Count == 0)
                    return;

                var baseline = new HashSet<Entity>(QueryRoutes());
                var tool = World.GetOrCreateSystemManaged<OsmImportToolSystem>();
                // One line per create-and-apply step (see OsmImportToolSystem.RunAndApply).
                var steps = planned.Select(p => (Action)(() =>
                {
                    var (line, prefab, stops) = p;
                    var e = EntityManager.CreateEntity();
                    EntityManager.AddComponentData(e, new CreationDefinition { m_Prefab = prefab });
                    EntityManager.AddComponentData(e, new ColorDefinition { m_Color = line.Color });
                    var waypoints = EntityManager.AddBuffer<WaypointDefinition>(e);
                    // Closed: the first stop again at the end completes the loop (GenerateRoutesSystem).
                    foreach (var (stop, position) in stops.Concat(new[] { stops[0] }))
                        waypoints.Add(new WaypointDefinition(position) { m_Connection = stop });
                    EntityManager.AddComponent<Updated>(e);
                    _transitLineDefinitions.Add(e);
                })).ToList();
                var started = tool.RunAndApply(steps,
                    () => NameCreatedLines(baseline, planned.Select(p => (p.Line, p.Stops[0].Stop, p.Stops.Count)).ToList(), fileName, lines.Count));
                if (!started)
                    Mod.log.Warn("New city: the importer's tool was busy; transit lines not created.");
            }
            catch (Exception ex)
            {
                Mod.log.Error(ex);
            }
        }

        private List<Entity> QueryRoutes()
        {
            using var query = EntityManager.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Route>(), ComponentType.ReadOnly<TransportLine>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            using var routes = query.ToEntityArray(Allocator.Temp);
            return routes.ToList();
        }

        /// <summary>After the apply: names each new line after its OSM line (matched by its first stop and stop count) and logs the result.</summary>
        private void NameCreatedLines(HashSet<Entity> baseline, List<(TransitLineRecord Line, Entity FirstStop, int Count)> planned, string fileName, int saved)
        {
            foreach (var e in _transitLineDefinitions)
                if (EntityManager.Exists(e))
                    EntityManager.DestroyEntity(e);
            _transitLineDefinitions.Clear();

            var created = QueryRoutes().Where(r => !baseline.Contains(r)).ToList();
            var named = 0;
            var remaining = new List<(TransitLineRecord Line, Entity FirstStop, int Count)>(planned);
            foreach (var route in created)
            {
                if (!EntityManager.HasBuffer<RouteWaypoint>(route))
                    continue;
                var waypoints = EntityManager.GetBuffer<RouteWaypoint>(route, true);
                if (waypoints.Length == 0)
                    continue;
                var first = EntityManager.HasComponent<Connected>(waypoints[0].m_Waypoint)
                    ? EntityManager.GetComponentData<Connected>(waypoints[0].m_Waypoint).m_Connected
                    : Entity.Null;
                var match = remaining.FindIndex(p => p.FirstStop == first && p.Count == waypoints.Length);
                if (match < 0)
                    continue;
                var line = remaining[match].Line;
                remaining.RemoveAt(match);
                var label = line.Ref.Length > 0 && !line.Name.StartsWith(line.Ref, StringComparison.Ordinal) && line.Name != line.Ref
                    ? $"{line.Ref} {line.Name}"
                    : line.Name;
                if (label.Length > 0)
                {
                    PendingLineNames.Add((route, label));
                    named++;
                }
                _createdLines.Add((route, line.Mode, label.Length > 0 ? label : line.Mode.ToString()));
            }
            if (_createdLines.Count > 0)
                _framesUntilLineCheck = LineCheckDelayFrames;
            Mod.log.Info($"New city: created {created.Count} of {planned.Count} transit lines from {fileName} ({saved} saved; {named} named after OSM). " +
                         "They get vehicles once the city has a bus or tram depot.");
        }
    }
}
