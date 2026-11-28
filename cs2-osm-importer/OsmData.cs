using System;
using System.Collections.Generic;
using Unity.Entities;
using Unity.Mathematics;

namespace cs2_osm_importer
{
    internal enum OsmSidewalkType
    {
        None = 0,
        Sidewalk = 1,
        WideSidewalk = 2,
    }

    internal enum OsmParkingSideType
    {
        None = 0,
        Left = 1,
        Right = 2,
        Both = 3,
    }

    internal enum OsmParkingStyleType
    {
        None = 0,
        Parallel = 1,
        Diagonal = 2,
        Perpendicular = 3,
    }

    internal enum OsmRoadFeatureSide
    {
        None = 0,
        Left = 1,
        Right = 2,
        Both = 3,
    }

    internal struct OsmImportDefinition : IComponentData
    {
        public int SessionId;
    }

    internal sealed class OsmImportOptions
    {
        public string Path { get; set; } = string.Empty;
        public float SimplifyToleranceMeters { get; set; } = 1f;
        /// <summary>
        /// Drops road points that lie on the straight line between their neighbours, within these tolerances: in plan
        /// (map position, so straight roads stay exactly on OSM) and in height (how closely the road follows the ground
        /// between its points). Junctions, shared points and node features are always kept. 0 turns it off.
        /// </summary>
        public float SimplifyPlanToleranceMeters { get; set; } = 0.05f;
        public float SimplifyHeightToleranceMeters { get; set; } = 0.5f;
        public float CurveToleranceMeters { get; set; } = 0.5f;
        public float ScaleFactor { get; set; } = 1f;
        public float ElevationMeters { get; set; } = 0.2f;
        public float LayerElevationStepMeters { get; set; } = 10f;
        public float BridgeElevationMeters { get; set; } = 10f;
        public float TunnelDepthMeters { get; set; } = 10f;
        public float CoveredDepthMeters { get; set; } = 10f;
        public float EmbankmentElevationMeters { get; set; } = 3f;
        public float CuttingDepthMeters { get; set; } = 3f;
        public bool UseImportHighwayTypesFilter { get; set; }
        public HashSet<string> ImportHighwayTypes { get; set; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        public string PriorityRoadNamesPath { get; set; } = string.Empty;
        public string RoadPrefabName { get; set; } = string.Empty;
        public int MaxWays { get; set; } = 10000;
    }

    internal sealed class OsmGenerateOptions
    {
        public HashSet<string> HighwayTypes { get; } = new HashSet<string>();
        public float IntersectionThresholdMeters { get; set; } = 8f;
        public bool GenerateBikeLanes { get; set; } = true;
        public bool GenerateTurnRestrictions { get; set; } = true;
        public bool GenerateCrosswalks { get; set; } = true;
        public bool GenerateStopSigns { get; set; } = true;
        public bool GenerateTrafficLights { get; set; } = true;
        public bool GenerateRestrictedLanes { get; set; } = true;

        // Build amenity=parking surface lots (pavement + aisles + working stalls) and skip the OSM parking aisles
        // inside them, which the generated aisles replace.
        public bool GenerateParkingLots { get; set; } = true;

        // Build leisure=park areas: grass in the outline, vanilla park buildings along its streets (leisure,
        // attractiveness, maintenance) and trees in the woods mapped inside it (land value).
        public bool GenerateParks { get; set; } = true;

        // At most about this many park buildings (and mapped playgrounds / dog parks) in the whole import. Every park
        // gets its area-based share scaled down alike (at least one building), and the biggest parks are served first;
        // parks after the limit keep their grass and trees. -1 = no limit. Every park building carries a service
        // coverage list over the street network that the game recomputes in the background, and on a city-sized
        // network it is long. Full Seattle (828 park buildings, 15.6 million list entries): about seven 1 s stalls in
        // 40 s and a simulation at 51 frames a second. With 300: 110 frames a second, 26 world updates over 100 ms
        // (none over 200 ms). With 150: 138 frames a second, none over 100 ms. With none: 188.
        public int MaxParkBuildings { get; set; } = 150;

        // Fill natural=water lakes, ponds and reservoirs with water sources at their shore height (the heightmap
        // must have the lake bed below the shore).
        public bool GenerateLakes { get; set; } = true;

        // Zone the roadside zone cells from what OSM records on that land (building types, land use, shops and
        // offices). Off by default. With ZoneFromNeighbours, cells OSM says nothing about take the zone of the
        // nearby zoned frontage; without it they stay unzoned.
        public bool GenerateZoning { get; set; }
        public bool ZoneFromNeighbours { get; set; } = true;

        // Cells this close to the playable map edge (or beyond it) are never zoned: houses that grow there stand where
        // the roads are cut off, with no pavements, pipes or power (full Seattle: 273 "No Pedestrian Access" icons).
        public float ZoneEdgeInsetMeters { get; set; } = 25f;

        // Zone only inside these areas, for testing one part of a city. Empty = everywhere. Each area is
        // "name:south,west,north,east" in degrees (name optional), areas separated by ';'. OSM has no neighbourhood
        // outlines, only a point per neighbourhood, so an area is a rectangle you give.
        public string ZoneOnlyAreas { get; set; } = string.Empty;

        // Where OSM maps no water, sewage, garbage, death care, police or fire facility, place one of the vanilla
        // buildings for each stretch of zoned housing (about one water tower per 2,000 citizens of zoning, one sewage
        // plant per 15,000, a landfill, cemetery, police and fire station and clinic per few thousand), as a player would.
        // Off by default: they are a guess from the zoning, not from OSM. Needs GenerateZoning.
        public bool GenerateEssentials { get; set; }

        // Place OSM public services (schools, hospitals, fire and police stations, town halls, post offices...) as the
        // best-fitting vanilla service building, by group. Off by default: a city pays upkeep for each from the start.
        public bool GenerateServices { get; set; }
        public bool ServicesEducation { get; set; } = true;
        public bool ServicesHealth { get; set; } = true;
        public bool ServicesFirePolice { get; set; } = true;
        public bool ServicesAdminPost { get; set; } = true;

        // Public transport from OSM (advanced, off by default): bus and tram stops and rail and subway stations placed
        // as vanilla stops and stations, and the OSM lines that serve them. A city pays upkeep for every station and
        // line, and they only make sense once the streets and tracks are in, so the player opts in.
        public bool GenerateTransit { get; set; }
        public bool TransitStops { get; set; } = true;
        public bool TransitLines { get; set; } = true;

        // Zone university and college campuses: their land (mapped campus buildings and grounds) is zoned for offices
        // instead of staying empty like a school's (needs GenerateZoning). The campus's main building is still the
        // vanilla university placed by the service buildings; a vanilla college is 176 x 128 m, too big to add more.
        public bool ZoneCampuses { get; set; } = true;

        // Electricity and water: OSM power lines (to the map edge, where the city imports power) and substations as
        // transformer stations, and water pipes from the streets to the map edge (fresh water in, sewage out).
        public bool GenerateUtilities { get; set; } = true;

        // How many water pipes to the map edge GenerateUtilities builds, spread over the map sides: -1 = one beside
        // every street that leaves the map, 0 = none (power only), n = at most n. The game's water pipe solver gets much
        // slower with each connection on a city-sized network: on full Seattle (180,000 street edges) the solver cost
        // the main thread under 1 ms a frame with 1 pipe (no world update over 103 ms), 8 ms with 4 (about seven
        // 1.5 s stalls in 40 s), 244 ms with 16 and 454 ms with 56 (stalls of 10 s and more), against a simulation that
        // ran at 46 frames a second with none.
        public int MaxWaterConnections { get; set; } = 1;

        // Build only the map's starting tiles, plus the highways and railways (and with KeepArterials the primary roads)
        // across the whole map that tie them to the map edge (OsmParser.CutToStartArea).
        public bool StartingTilesOnly { get; set; }
        public bool KeepArterials { get; set; }

        // Build only inside these areas (same "name:south,west,north,east;..." format as ZoneOnlyAreas), cut like the
        // starting tiles: roads end just inside the edge, and highways and railways still run across the whole map.
        // Empty = the whole map. Ignored with StartingTilesOnly.
        public string ImportOnlyAreas { get; set; } = string.Empty;

        // A city started on the map unlocks every map tile (kept in the map's zoning file, see ZoneCells).
        public bool UnlockAllTiles { get; set; } = true;

        // Road segments queued per frame within a generation phase. 0 (default) = all in one frame, which avoids
        // CS2 merging new points into nodes from earlier frames (see OsmImportSystem.SegmentsPerFrameLimit).
        // Only lower it to spread a very large import over frames, at the cost of broken chains at batch boundaries.
        public int SegmentsPerFrame { get; set; }
    }

    internal sealed class OsmImportResult
    {
        public bool Success { get; set; }
        public string Message { get; set; } = string.Empty;
        public int ParsedNodes { get; set; }
        public int ParsedWays { get; set; }
        public int ImportedSegments { get; set; }
    }

    internal sealed class OsmDocument
    {
        public List<OsmWay> Ways { get; } = new List<OsmWay>();
        public int NodeCount { get; set; }
        public int InferredLaneCount { get; set; }
        public double CenterLat { get; set; }
        public double CenterLon { get; set; }
        public float ElevationMeters { get; set; }
        public float3 Min { get; set; }
        public float3 Max { get; set; }
        public float3 OriginOffset { get; set; }
        public bool HasBounds { get; set; }

        // Projected XZ position (meters, scale applied) of every road node, before interpolation,
        // simplification or way merging. Used as ground truth by the geometry report.
        public Dictionary<long, float2> SourceNodePositions { get; } = new Dictionary<long, float2>();

        // amenity=parking areas (closed ways and multipolygon outer rings), projected like the roads.
        public List<OsmParkingArea> ParkingAreas { get; } = new List<OsmParkingArea>();

        // leisure=park outlines with the woods mapped inside them.
        public List<OsmParkArea> Parks { get; } = new List<OsmParkArea>();

        // Lakes, ponds and reservoirs (natural=water that is not a river, stream or canal).
        public List<OsmLake> Lakes { get; } = new List<OsmLake>();

        // Where a bridge crosses a way that dips under it: generation lowers the ground there to that way's height,
        // the trench the heightmap has filled in (see OsmImportSystem.Trenches).
        public List<OsmTrench> Trenches { get; } = new List<OsmTrench>();

        // What OSM says the land is used for: building footprints and land-use areas, each with the zone it implies
        // (see OsmParser.Zoning). Generation zones the roadside cells from them when zoning is on.
        public List<OsmZoneArea> ZoneAreas { get; } = new List<OsmZoneArea>();
        public List<OsmServiceArea> ServiceAreas { get; } = new List<OsmServiceArea>();
        // Every natural=water area (lakes, rivers, canals, ponds) and reservoir, with its islands as holes: Generate
        // clears the map's own trees out of them.
        public List<OsmLake> WaterAreas { get; } = new List<OsmLake>();
        public List<OsmPowerLine> PowerLines { get; } = new List<OsmPowerLine>();
        public List<OsmSubstation> Substations { get; } = new List<OsmSubstation>();

        // Public transport (OsmParser.Transit): where passengers board (bus and tram stops, rail and subway stations)
        // and the lines that serve them (route relations, one per direction). Only read when the import asks for it.
        public List<OsmTransitStop> TransitStops { get; } = new List<OsmTransitStop>();
        public List<OsmTransitRoute> TransitRoutes { get; } = new List<OsmTransitRoute>();
    }

    /// <summary>The vehicle a stop or line is for. Trolleybuses ride as buses; light rail as trams.</summary>
    internal enum OsmTransitMode : byte
    {
        Bus,
        Tram,
        Train,
        Subway,
    }

    /// <summary>
    /// A place passengers board: a bus or tram stop (a platform or pole beside the road or track) or a rail or subway
    /// station (one per station, however many platforms OSM maps).
    /// </summary>
    internal sealed class OsmTransitStop
    {
        public long Id { get; set; }
        public OsmTransitMode Mode { get; set; }
        public bool IsStation { get; set; }
        public string Name { get; set; } = string.Empty;
        public float2 Position { get; set; }
    }

    /// <summary>
    /// One direction of an OSM public transport line (a type=route relation), its stops in order. The directions of one
    /// line share MasterId (its route_master relation, 0 when there is none).
    /// </summary>
    internal sealed class OsmTransitRoute
    {
        public long Id { get; set; }
        public long MasterId { get; set; }
        public OsmTransitMode Mode { get; set; }
        public string Ref { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        // OSM colour tag as written (#RRGGBB or a CSS name); empty when not mapped.
        public string Colour { get; set; } = string.Empty;
        public string Operator { get; set; } = string.Empty;
        public List<float2> Stops { get; } = new List<float2>();
        // The ways the line runs along, in relation order (for following the mapped path between stops).
        public List<long> WayIds { get; } = new List<long>();
    }

    /// <summary>The zone a piece of land implies. NoZone: land that must stay unzoned (schools, parks, rail).</summary>
    internal enum OsmZoneKind : byte
    {
        NoZone,
        ResidentialLow,
        ResidentialRow,
        ResidentialMedium,
        ResidentialHigh,
        ResidentialMixed,
        CommercialLow,
        CommercialHigh,
        OfficeLow,
        OfficeHigh,
        Industrial,
    }

    internal sealed class OsmZoneArea
    {
        public long Id { get; set; }
        public OsmZoneKind Kind { get; set; }
        // A building footprint (decides the zone of the frontage in front of it) or a land-use area (fallback).
        public bool IsBuilding { get; set; }
        // Part of a university or college campus (a campus building or the grounds): NoZone, unless ZoneCampuses.
        public bool Campus { get; set; }
        public float AreaSquareMeters { get; set; }
        public List<float2> Ring { get; } = new List<float2>();
    }

    internal enum OsmServiceKind
    {
        ElementarySchool,
        HighSchool,
        College,
        University,
        Hospital,
        Clinic,
        Cemetery,
        FireStation,
        PoliceStation,
        Prison,
        TownHall,
        PostOffice,
        // Utility facilities (the "Power and water" option, not "Service buildings").
        WastewaterPlant,
        WaterWorks,
        WaterPumpingStation,
        WaterTower,
        PowerPlantGas,
        PowerPlantCoal,
        PowerPlantNuclear,
        PowerPlantSolar,
        WindTurbine,
        // A mapped university or college building: placed as a vanilla office on the campus (OsmImportSystem.Campus).
        CampusOffice,
        // Transit depots OSM maps (OsmParser.Transit; the "Transit lines" option): lines get their vehicles from them.
        BusDepot,
        TramDepot,
        // Light rail runs on subway track in game, so its maintenance facility is a subway yard.
        SubwayYard,
    }

    internal enum OsmServiceGroup
    {
        Education,
        Health,
        FirePolice,
        AdminPost,
        Utilities,
        Transit,
    }

    internal sealed class OsmServiceArea
    {
        public long Id { get; set; }
        public OsmServiceKind Kind { get; set; }
        public string Name { get; set; } = string.Empty;
        // A site (amenity area: school grounds, hospital campus) the vanilla building must fit inside, or a building
        // footprint it must cover without covering the neighbouring buildings in Obstacles.
        public bool IsSite { get; set; }
        // A search square around a spot (essential services), not mapped grounds: no road on it is the site's own.
        public bool IsSearchSquare { get; set; }
        public List<float2> Ring { get; } = new List<float2>();
        public List<List<float2>> Obstacles { get; } = new List<List<float2>>();
    }

    internal sealed class OsmPowerLine
    {
        public long Id { get; set; }
        // power=cable (underground or under water) rather than an overhead line.
        public bool Cable { get; set; }
        public int VoltageKv { get; set; }
        // World XZ, in order; NodeIds aligned (0 for points added by clipping).
        public List<float2> Points { get; } = new List<float2>();
        public List<long> NodeIds { get; } = new List<long>();
    }

    internal sealed class OsmSubstation
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        // The fenced site; a 30 m square around the point for a substation mapped as a point.
        public bool IsPoint { get; set; }
        public List<float2> Ring { get; } = new List<float2>();
    }

    internal sealed class OsmLake
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public List<float2> Ring { get; } = new List<float2>();
        public List<List<float2>> Holes { get; } = new List<List<float2>>();
        public float AreaSquareMeters { get; set; }
    }

    internal sealed class OsmParkArea
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;

        // Outline in world XZ, counter-clockwise, without a repeated closing point. Holes are ignored.
        public List<float2> Ring { get; } = new List<float2>();

        // natural=wood / landuse=forest outlines lying inside the park.
        public List<List<float2>> Woods { get; } = new List<List<float2>>();
        public float AreaSquareMeters { get; set; }

        // Public playgrounds and dog parks mapped inside the park (or, for a standalone dog park, the park itself).
        public List<OsmParkFeature> Features { get; } = new List<OsmParkFeature>();

        // Holes in the park's multipolygon and water mapped inside it (lakes, ponds): nothing is placed on them.
        public List<List<float2>> Obstacles { get; } = new List<List<float2>>();

        // A public dog park outside any park, built as a small park of its own (gets no other park buildings).
        public bool IsStandaloneFeature { get; set; }
    }

    internal enum OsmParkFeatureKind
    {
        Playground = 0,
        DogPark = 1,
    }

    internal sealed class OsmParkFeature
    {
        public long Id { get; set; }
        public OsmParkFeatureKind Kind { get; set; }
        public bool FromPoint { get; set; }
        public float2 Center { get; set; }
        public float AreaSquareMeters { get; set; }

        // Mapped outline, or a square of the typical size for a feature mapped as a point.
        public List<float2> Ring { get; } = new List<float2>();
    }

    internal enum OsmParkingKind
    {
        Surface = 0,
        MultiStorey = 1,
        Underground = 2,
        Rooftop = 3,
        StreetSide = 4,
        Other = 5,
    }

    internal sealed class OsmParkingArea
    {
        public long Id { get; set; }
        public bool FromRelation { get; set; }
        public string Name { get; set; } = string.Empty;
        public OsmParkingKind Kind { get; set; }
        public int Capacity { get; set; }

        // Outline in world XZ (metres, scale applied), counter-clockwise, without a repeated closing point.
        public List<float2> Ring { get; } = new List<float2>();
    }

    internal sealed class OsmTrench
    {
        public float2 Center;
        // Unit direction of the way below; the trench runs along it.
        public float2 Direction;
        // Half the trench's length along the way below (the bridge's half width plus a margin) and half its width.
        public float HalfLength;
        public float HalfWidth;
        // Ground height at the bottom: the way below's height there.
        public float Floor;
    }

    internal sealed class OsmWay
    {
        public long Id { get; set; }
        public string Name { get; set; } = string.Empty;
        public string Ref { get; set; } = string.Empty;
        public string Highway { get; set; } = string.Empty;
        public string Footway { get; set; } = string.Empty;
        // cycleway=* as tagged on the way itself ("crossing" on a bike crossing drawn across a road).
        public string CyclewayTag { get; set; } = string.Empty;
        public string SidewalkTag { get; set; } = string.Empty;
        // A crossing way tagged crossing=unmarked/informal/no or crossing:markings=no.
        public bool IsUnmarkedCrossing { get; set; }
        public bool IsRoundabout { get; set; }

        // service=parking_aisle lying inside an imported surface parking lot (replaced by the lot's own aisles).
        public bool IsParkingAisle { get; set; }
        public bool IsInsideParkingLot { get; set; }

        // Small roundabout built as a CS2 roundabout object on a single junction node instead of as a ring road.
        // The ring itself is not queued; connecting ways are extended to RoundaboutCenter (see OsmParser.ConvertRoundabouts).
        public bool IsNodeRoundabout { get; set; }
        public float3 RoundaboutCenter { get; set; }
        public float RoundaboutRadius { get; set; }
        public int Lanes { get; set; }
        public int LanesForward { get; set; }
        public int LanesBackward { get; set; }
        public int LanesBothWays { get; set; }
        public bool HasExplicitLaneCount { get; set; }
        public bool UsesStructuralElevation { get; set; }
        public bool IsBridge { get; set; }
        // man_made=pier: a flat deck over the water; its height is set from the water level at generation.
        public bool IsPier { get; set; }
        public bool IsTunnel { get; set; }
        // OSM layer=* (0 when untagged): which ways may cross without meeting.
        public int Layer { get; set; }
        // indoor=* (not "no"): a corridor inside a building, not built as a way crossing anything outdoors.
        public bool IsIndoor { get; set; }
        public bool IsOneWay { get; set; }
        public int OneWayDirection { get; set; }
        public float BaseElevationOffsetMeters { get; set; }
        public int InclineDirection { get; set; }
        public float InclinePercent { get; set; }
        public OsmSidewalkType Sidewalk { get; set; }
        public OsmParkingSideType ParkingSide { get; set; }
        public OsmParkingStyleType ParkingStyle { get; set; }
        public bool HasBikeLanes { get; set; }
        public bool HasTurnRestrictions { get; set; }
        public bool HasRestrictedLanes { get; set; }
        public OsmRoadFeatureSide BikeLaneSide { get; set; }
        public OsmRoadFeatureSide RestrictedLaneSide { get; set; }
        public List<long> NodeIds { get; } = new List<long>();
        public List<float> TerrainHeights { get; } = new List<float>();
        public List<float3> Points { get; } = new List<float3>();
        public List<OsmRoadNodeFeature> Crosswalks { get; } = new List<OsmRoadNodeFeature>();
        // OSM crossings within a few metres of a junction: not upgrades of their own (the junction draws crosswalks),
        // but they say which of the junction's legs has a real crossing.
        public List<OsmRoadNodeFeature> JunctionCrossings { get; } = new List<OsmRoadNodeFeature>();
        // Stretches of this road (start and end in plan) where a tram runs along it: built as the road's tram tracks.
        public List<(float2 A, float2 B)> TramStretches { get; } = new List<(float2 A, float2 B)>();
        public List<OsmRoadNodeFeature> StopSigns { get; } = new List<OsmRoadNodeFeature>();
        public List<OsmRoadNodeFeature> TrafficLights { get; } = new List<OsmRoadNodeFeature>();
        public List<OsmTurnRestriction> TurnRestrictions { get; } = new List<OsmTurnRestriction>();
    }

    internal sealed class OsmRoadNodeFeature
    {
        public long NodeId { get; set; }
        public float3 Position { get; set; }
    }

    internal sealed class OsmTurnRestriction
    {
        public long ViaNodeId { get; set; }
        public float3 ViaPosition { get; set; }
        public bool ForbidLeftTurn { get; set; }
        public bool ForbidRightTurn { get; set; }
        public bool ForbidStraight { get; set; }
        public bool ForbidUTurn { get; set; }
    }
}
