using System;
using System.Collections.Generic;
using System.Linq;
using Game.Common;
using Game.Prefabs;
using Game.Tools;
using Game.Zones;
using Unity.Collections;
using Unity.Entities;
using Unity.Mathematics;

namespace cs2_osm_importer
{
    /// <summary>
    /// Zones the roadside zone cells from what OSM records on the land behind them (OsmParser.Zoning): the game then
    /// grows its own buildings there as demand allows.
    ///
    /// CS2 keeps zoning in blocks of 8 m cells along each zonable road, up to 6 cells deep, row 0 at the road. Each
    /// column of a block (one 8 m strip of frontage, front to back) takes the zone of the first OSM building found in
    /// it; a column with no building takes the land-use area at its front; a column OSM says nothing about takes the
    /// zone most of the zoned frontage within ZoneNeighbourRadii has (when that option is on). Cells the game blocks
    /// (paths, parking lots, parks behind them) or that lie in land that stays unzoned (schools, parks, rail land) are
    /// left alone, and cells already zoned are never changed. The cells are written directly and their block marked
    /// Updated, which is what the zone tool's apply does (Game.Tools.ApplyZonesSystem). A saved map loses zoning, so the
    /// columns are also written to a file that a new city on the map zones from (ZoneCells, OsmCityStartSystem).
    /// </summary>
    public partial class OsmImportSystem
    {
        private enum ZoneStep { NotStarted, Settling, Done }

        // Frames to wait after the parks for the game to build the new roads' zone blocks and block their cells.
        private const int ZoneSettleFrames = 30;
        // A column OSM says nothing about copies the zoned frontage within the first of these distances (front cell to
        // front cell) that has any, widening when none is near.
        private static readonly float[] ZoneNeighbourRadii = { 24f, 48f, 96f, 200f };
        // Passes per radius; each pass reaches one step further, and a radius stops when a pass decides nothing.
        private const int ZoneNeighbourPasses = 200;

        private ZoneStep _zoneStep = ZoneStep.NotStarted;
        private int _zoneSettleFrames;
        // The columns this generation zoned (for the essential services that follow: where the housing is).
        private List<ZoneColumnRecord> _zonedColumns = new List<ZoneColumnRecord>();

        /// <summary>"name:south,west,north,east;..." in degrees as world rectangles; null when no area is given.</summary>
        private static List<(string Name, float2 Min, float2 Max)> ParseZoneAreas(string spec, OsmDocument document)
        {
            if (string.IsNullOrWhiteSpace(spec) || document == null)
                return null;
            var result = new List<(string, float2, float2)>();
            foreach (var part in spec.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var name = string.Empty;
                var numbers = part;
                var colon = part.IndexOf(':');
                if (colon >= 0)
                {
                    name = part.Substring(0, colon).Trim();
                    numbers = part.Substring(colon + 1);
                }
                var v = numbers.Split(',').Select(s => double.TryParse(s.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : double.NaN).ToArray();
                if (v.Length != 4 || v.Any(double.IsNaN))
                {
                    Mod.log.Warn($"Zoning: area '{part}' is not south,west,north,east in degrees; ignored.");
                    continue;
                }
                var a = OsmParser.ProjectToWorld(document, v[0], v[1]);
                var b = OsmParser.ProjectToWorld(document, v[2], v[3]);
                result.Add((name, math.min(a, b), math.max(a, b)));
            }
            return result.Count == 0 ? null : result;
        }

        private void ResetZoneState()
        {
            _zoneStep = ZoneStep.NotStarted;
            _zoneSettleFrames = 0;
        }

        /// <summary>One step per call. True while the zoning needs more frames.</summary>
        private bool ProcessZoneStep()
        {
            try
            {
                switch (_zoneStep)
                {
                    case ZoneStep.NotStarted:
                        _zoneStep = ZoneStep.Done;
                        // Also without zoning when the map's cities unlock every tile: the file carries that choice.
                        if (_activeGenerateOptions == null || _document == null ||
                            !(_activeGenerateOptions.GenerateZoning || _activeGenerateOptions.UnlockAllTiles))
                            return false;
                        _zoneStep = ZoneStep.Settling;
                        _zoneSettleFrames = 0;
                        SetStatus(L("OsmImporter.Status.Zoning", "Zoning from OSM land use..."));
                        return true;

                    case ZoneStep.Settling:
                        if (++_zoneSettleFrames < ZoneSettleFrames)
                            return true;
                        ApplyOsmZoning(_activeGenerateOptions.GenerateZoning, _activeGenerateOptions.ZoneFromNeighbours,
                            _activeGenerateOptions.UnlockAllTiles ? ZoneCells.FlagUnlockAllTiles : 0);
                        _zoneStep = ZoneStep.Done;
                        _postStepSettle = true;
                        return true;

                    default:
                        return false;
                }
            }
            catch (Exception ex)
            {
                Mod.log.Error(ex);
                _zoneStep = ZoneStep.Done;
                return false;
            }
        }

        private sealed class ZoneColumn
        {
            public Entity Block;
            public int X;
            public int Depth;
            public float2 Front;
            public OsmZoneKind? Kind;
            public bool FromNeighbours;
            // The zone came from a university or college's land (ZoneCampuses): finished office buildings go here.
            public bool Campus;
        }

        private void ApplyOsmZoning(bool zone, bool fromNeighbours, int flags)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var buildings = new OsmParser.ZoneAreaIndex(_document.ZoneAreas.Where(a => a.IsBuilding));
            var land = new OsmParser.ZoneAreaIndex(_document.ZoneAreas.Where(a => !a.IsBuilding));
            // Zone campuses: a university or college's buildings and grounds are zoned for low-rise offices instead of
            // staying unzoned like a school's (the high office zone grows skyscrapers, which a campus does not have).
            var zoneCampuses = _activeGenerateOptions?.ZoneCampuses ?? false;
            OsmZoneKind Effective(OsmZoneArea a) => zoneCampuses && a.Campus ? OsmZoneKind.OfficeLow : a.Kind;
            bool NoZoneAt(float2 p) =>
                buildings.Find(p, a => Effective(a) == OsmZoneKind.NoZone) != null || (land.Find(p) is OsmZoneArea l && Effective(l) == OsmZoneKind.NoZone);

            using var blocks = ZoneCells.QueryBlocks(EntityManager);

            // Columns near or beyond the playable edge, and (when asked) outside the chosen areas, stay unzoned.
            var options = _activeGenerateOptions;
            var edgeInset = options?.ZoneEdgeInsetMeters ?? 25f;
            var areas = ParseZoneAreas(options?.ZoneOnlyAreas, _document);
            int skippedEdge = 0, skippedOutsideAreas = 0;

            // 1. Each column's zone from the building (or land-use area) behind its frontage.
            var columns = new List<ZoneColumn>();
            foreach (var entity in blocks)
            {
                var block = EntityManager.GetComponentData<Block>(entity);
                var cells = EntityManager.GetBuffer<Cell>(entity, true);
                var right = new float2(block.m_Direction.y, -block.m_Direction.x);
                for (var x = 0; x < block.m_Size.x; x++)
                {
                    var front = ZoneUtils.GetCellPosition(block, new int2(x, 0)).xz;
                    if (!OsmParser.InsidePlayableArea(front, edgeInset))
                    {
                        skippedEdge++;
                        continue;
                    }
                    if (areas != null && !areas.Any(a => front.x >= a.Min.x && front.x <= a.Max.x && front.y >= a.Min.y && front.y <= a.Max.y))
                    {
                        skippedOutsideAreas++;
                        continue;
                    }
                    var column = new ZoneColumn { Block = entity, X = x, Front = front };
                    for (var y = 0; y < block.m_Size.y; y++)
                    {
                        var cell = cells[y * block.m_Size.x + x];
                        if ((cell.m_State & CellFlags.Visible) == 0 || (cell.m_State & CellFlags.Blocked) != 0)
                            break;
                        var c = ZoneUtils.GetCellPosition(block, new int2(x, y)).xz;
                        if (NoZoneAt(c))
                        {
                            column.Kind ??= OsmZoneKind.NoZone;
                            break;
                        }
                        column.Depth = y + 1;
                        if (column.Kind == null)
                        {
                            foreach (var p in new[] { c, c + right * 2.5f, c - right * 2.5f })
                            {
                                var b = buildings.Find(p, a => Effective(a) != OsmZoneKind.NoZone);
                                if (b != null)
                                {
                                    column.Kind = Effective(b);
                                    column.Campus = zoneCampuses && b.Campus;
                                    break;
                                }
                            }
                        }
                    }
                    if (column.Depth == 0)
                        continue;
                    if (column.Kind == null)
                    {
                        for (var y = 0; y < math.min(2, column.Depth) && column.Kind == null; y++)
                            if (land.Find(ZoneUtils.GetCellPosition(block, new int2(x, y)).xz) is OsmZoneArea landArea)
                            {
                                column.Kind = Effective(landArea);
                                column.Campus = zoneCampuses && landArea.Campus;
                            }
                    }
                    columns.Add(column);
                }
            }

            // 2. Columns OSM says nothing about: the zone most nearby known frontage has.
            var filled = 0;
            if (fromNeighbours)
            {
                // Each radius repeats until no more columns are decided, so a whole block OSM maps no use for (plain
                // building=yes) takes the zone of the streets around it; the wider radii then reach across avenues and to
                // islands of streets no mapped building is near.
                foreach (var radius in ZoneNeighbourRadii)
                {
                    var cellSize = radius;
                    for (var pass = 0; pass < ZoneNeighbourPasses; pass++)
                    {
                        var grid = new Dictionary<(int, int), List<ZoneColumn>>();
                        // Land that stays unzoned (a school, a park) does not vote: it says nothing about the streets beside it.
                        foreach (var c in columns.Where(c => c.Kind != null && c.Kind != OsmZoneKind.NoZone))
                        {
                            var key = ((int)math.floor(c.Front.x / cellSize), (int)math.floor(c.Front.y / cellSize));
                            if (!grid.TryGetValue(key, out var list))
                                grid[key] = list = new List<ZoneColumn>();
                            list.Add(c);
                        }
                        var decided = new List<(ZoneColumn Column, OsmZoneKind Kind)>();
                        foreach (var c in columns.Where(c => c.Kind == null))
                        {
                            var votes = new Dictionary<OsmZoneKind, int>();
                            var cx = (int)math.floor(c.Front.x / cellSize);
                            var cz = (int)math.floor(c.Front.y / cellSize);
                            for (var gx = cx - 1; gx <= cx + 1; gx++)
                                for (var gz = cz - 1; gz <= cz + 1; gz++)
                                    if (grid.TryGetValue((gx, gz), out var list))
                                        foreach (var n in list)
                                            if (math.distancesq(n.Front, c.Front) <= radius * radius)
                                                votes[n.Kind.Value] = votes.TryGetValue(n.Kind.Value, out var v) ? v + 1 : 1;
                            if (votes.Count > 0)
                                decided.Add((c, votes.OrderByDescending(v => v.Value).ThenBy(v => v.Key).First().Key));
                        }
                        if (decided.Count == 0)
                            break;
                        foreach (var (c, kind) in decided)
                        {
                            c.Kind = kind;
                            c.FromNeighbours = true;
                            filled++;
                        }
                    }
                }
            }

            // 3. Write the cells, and keep the columns for the city: a saved map loses its zoning (see ZoneCells).
            // Without zoning the file still lists every column (as NoZone, never applied): a city finds its map's file
            // by them, for the unlock-all-tiles choice.
            var records = zone
                ? columns.Where(c => c.Kind != null && c.Kind != OsmZoneKind.NoZone)
                    .Select(c => new ZoneColumnRecord { Front = c.Front, Kind = c.Kind.Value, Depth = (byte)c.Depth }).ToList()
                : columns.Select(c => new ZoneColumnRecord { Front = c.Front, Kind = OsmZoneKind.NoZone, Depth = (byte)c.Depth }).ToList();
            _zonedColumns = zone ? records : new List<ZoneColumnRecord>();
            _campusFronts = zone
                ? columns.Where(c => c.Campus && (c.Kind == OsmZoneKind.OfficeLow || c.Kind == OsmZoneKind.OfficeHigh)).Select(c => c.Front).ToList()
                : new List<float2>();
            var zoneTypes = ZoneCells.ResolveZoneTypes(EntityManager, _prefabSystem);
            var zonedCells = ZoneCells.Apply(EntityManager, blocks, records, zoneTypes, out _, out var blocksTouched);
            string file;
            try { file = ZoneCells.Save(records, flags); }
            catch (Exception ex) { file = "(not saved: " + ex.Message + ")"; }

            var known = columns.Count(c => c.Kind != null && !c.FromNeighbours);
            Mod.log.Info($"Zoning: skipped {skippedEdge} columns within {edgeInset:F0} m of the playable edge" +
                         (areas != null ? $" and {skippedOutsideAreas} outside the {areas.Count} chosen areas" : string.Empty) + ".");
            Mod.log.Info($"Zoning: {blocks.Length} zone blocks, {columns.Count} columns of open frontage: {known} from OSM, {filled} from neighbours, " +
                         $"{columns.Count(c => c.Kind == null)} left unzoned, {columns.Count(c => c.Kind == OsmZoneKind.NoZone)} on land that stays unzoned. " +
                         $"{zonedCells.Values.Sum()} cells zoned in {blocksTouched} blocks (" +
                         string.Join(", ", zonedCells.OrderBy(k => k.Key).Select(k => $"{k.Key}={k.Value}")) + $") in {clock.Elapsed.TotalSeconds:F1} s. " +
                         $"A saved map does not keep zoning: a new city on it zones from {file}.");
        }
    }
}
