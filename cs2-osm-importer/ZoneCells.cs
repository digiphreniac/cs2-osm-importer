using System;
using System.Collections.Generic;
using System.IO;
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
    /// One 8 m strip of roadside frontage to zone: its front cell's position (row 0, at the road), the zone and how
    /// many cells deep.
    /// </summary>
    internal struct ZoneColumnRecord
    {
        public float2 Front;
        public OsmZoneKind Kind;
        public byte Depth;
    }

    /// <summary>
    /// Writes zone columns into the game's zone cells, and keeps them in a file between the editor and the city.
    ///
    /// A saved map does not keep zoning: zoned cells read back unzoned when the map is opened again in the editor or a
    /// city is started from it (verified in game on the Capitol Hill crop; the blocks and their cells come back, the
    /// zone types do not). So Generate writes the columns it zoned to ModsData/cs2_osm_importer/zoning, and a new city
    /// applies the file whose columns match its zone blocks (OsmCityStartSystem). No map name is needed, and each
    /// imported map keeps its own file.
    /// </summary>
    internal static class ZoneCells
    {
        private const uint FileMagic = 0x4E5A534F; // "OSZN"
        private const int FileVersion = 2;
        // File flags.
        public const int FlagUnlockAllTiles = 1;
        private const int KeptFiles = 20;
        // A column is found again at the block cell within this distance of its saved front position.
        private const float MatchMeters = 1f;

        // Zone prefab names per kind, first found wins (North American residential first, then European).
        private static readonly Dictionary<OsmZoneKind, string[]> PrefabNames = new Dictionary<OsmZoneKind, string[]>
        {
            { OsmZoneKind.ResidentialLow, new[] { "NA Residential Low", "EU Residential Low", "Residential Low" } },
            { OsmZoneKind.ResidentialRow, new[] { "NA Residential Medium Row", "EU Residential Medium Row" } },
            { OsmZoneKind.ResidentialMedium, new[] { "NA Residential Medium", "EU Residential Medium", "Residential Medium" } },
            { OsmZoneKind.ResidentialHigh, new[] { "NA Residential High", "EU Residential High", "Residential High" } },
            { OsmZoneKind.ResidentialMixed, new[] { "NA Residential Mixed", "EU Residential Mixed", "Residential Mixed" } },
            { OsmZoneKind.CommercialLow, new[] { "NA Commercial Low", "EU Commercial Low", "Commercial Low" } },
            { OsmZoneKind.CommercialHigh, new[] { "NA Commercial High", "EU Commercial High", "Commercial High" } },
            { OsmZoneKind.OfficeLow, new[] { "Office Low" } },
            { OsmZoneKind.OfficeHigh, new[] { "Office High" } },
            { OsmZoneKind.Industrial, new[] { "Industrial Manufacturing" } },
        };

        public static string Folder => Path.Combine(UnityEngine.Application.persistentDataPath, "ModsData", Mod.Id, "zoning");

        public static Dictionary<OsmZoneKind, ZoneType> ResolveZoneTypes(EntityManager em, PrefabSystem prefabSystem)
        {
            var byName = new Dictionary<string, Entity>(StringComparer.Ordinal);
            using (var q = em.CreateEntityQuery(ComponentType.ReadOnly<ZoneData>(), ComponentType.ReadOnly<PrefabData>()))
            using (var prefabs = q.ToEntityArray(Allocator.Temp))
                foreach (var p in prefabs)
                    byName[prefabSystem.GetPrefabName(p)] = p;
            var result = new Dictionary<OsmZoneKind, ZoneType>();
            var missing = new List<OsmZoneKind>();
            foreach (var pair in PrefabNames)
            {
                var name = pair.Value.FirstOrDefault(byName.ContainsKey);
                if (name == null)
                    missing.Add(pair.Key);
                else
                    result[pair.Key] = em.GetComponentData<ZoneData>(byName[name]).m_ZoneType;
            }
            if (missing.Count > 0)
                Mod.log.Warn($"Zoning: no zone prefab found for {string.Join(", ", missing)}; that land stays unzoned.");
            return result;
        }

        public static NativeArray<Entity> QueryBlocks(EntityManager em)
        {
            using var query = em.CreateEntityQuery(new EntityQueryDesc
            {
                All = new[] { ComponentType.ReadOnly<Block>(), ComponentType.ReadOnly<Cell>() },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>() },
            });
            return query.ToEntityArray(Allocator.Temp);
        }

        private static (int, int) Key(float2 p) => ((int)math.floor(p.x / MatchMeters), (int)math.floor(p.y / MatchMeters));

        /// <summary>Every block column's front cell, by position.</summary>
        private static Dictionary<(int, int), List<(Entity Block, int X, float2 Front)>> FrontIndex(EntityManager em, NativeArray<Entity> blocks)
        {
            var index = new Dictionary<(int, int), List<(Entity, int, float2)>>();
            foreach (var e in blocks)
            {
                var block = em.GetComponentData<Block>(e);
                for (var x = 0; x < block.m_Size.x; x++)
                {
                    var front = ZoneUtils.GetCellPosition(block, new int2(x, 0)).xz;
                    var key = Key(front);
                    if (!index.TryGetValue(key, out var list))
                        index[key] = list = new List<(Entity, int, float2)>(1);
                    list.Add((e, x, front));
                }
            }
            return index;
        }

        private static bool TryFind(Dictionary<(int, int), List<(Entity Block, int X, float2 Front)>> index, float2 p, out Entity block, out int x)
        {
            block = Entity.Null;
            x = 0;
            var best = MatchMeters;
            var (kx, kz) = Key(p);
            for (var dx = -1; dx <= 1; dx++)
                for (var dz = -1; dz <= 1; dz++)
                    if (index.TryGetValue((kx + dx, kz + dz), out var list))
                        foreach (var c in list)
                        {
                            var d = math.distance(c.Front, p);
                            if (d < best)
                            {
                                best = d;
                                block = c.Block;
                                x = c.X;
                            }
                        }
            return block != Entity.Null;
        }

        /// <summary>The share of the columns that have a block column at their position (which file is this map's).</summary>
        public static float MatchShare(EntityManager em, NativeArray<Entity> blocks, List<ZoneColumnRecord> columns)
        {
            if (columns.Count == 0)
                return 0f;
            var index = FrontIndex(em, blocks);
            var step = math.max(1, columns.Count / 2000);
            int tried = 0, found = 0;
            for (var i = 0; i < columns.Count; i += step)
            {
                tried++;
                if (TryFind(index, columns[i].Front, out _, out _))
                    found++;
            }
            return (float)found / tried;
        }

        /// <summary>
        /// Zones the cells of each column, front to back up to its depth, leaving cells that are already zoned, hidden
        /// or blocked. Returns the cells zoned per kind and how many columns had no block column at their position.
        /// </summary>
        public static Dictionary<OsmZoneKind, int> Apply(EntityManager em, NativeArray<Entity> blocks, List<ZoneColumnRecord> columns,
            Dictionary<OsmZoneKind, ZoneType> zoneTypes, out int notFound, out int blocksTouched)
        {
            var index = FrontIndex(em, blocks);
            var counts = new Dictionary<OsmZoneKind, int>();
            var touched = new HashSet<Entity>();
            notFound = 0;
            foreach (var c in columns)
            {
                if (!zoneTypes.TryGetValue(c.Kind, out var zone))
                    continue;
                if (!TryFind(index, c.Front, out var e, out var x))
                {
                    notFound++;
                    continue;
                }
                var block = em.GetComponentData<Block>(e);
                var cells = em.GetBuffer<Cell>(e);
                for (var y = 0; y < math.min(c.Depth, block.m_Size.y); y++)
                {
                    var i = y * block.m_Size.x + x;
                    var cell = cells[i];
                    if ((cell.m_State & CellFlags.Visible) == 0 || (cell.m_State & CellFlags.Blocked) != 0)
                        break;
                    if (!cell.m_Zone.Equals(ZoneType.None))
                        continue;
                    cell.m_Zone = zone;
                    cells[i] = cell;
                    touched.Add(e);
                    counts[c.Kind] = counts.TryGetValue(c.Kind, out var n) ? n + 1 : 1;
                }
            }
            // What the zone tool's apply does after changing a block's cells (Game.Tools.ApplyZonesSystem).
            foreach (var e in touched)
                em.AddComponent<Updated>(e);
            blocksTouched = touched.Count;
            return counts;
        }

        public static string Save(List<ZoneColumnRecord> columns, int flags)
        {
            Directory.CreateDirectory(Folder);
            var path = Path.Combine(Folder, $"zoning-{DateTime.Now:yyyyMMdd-HHmmss}.bin");
            using (var w = new BinaryWriter(File.Create(path)))
            {
                w.Write(FileMagic);
                w.Write(FileVersion);
                w.Write(flags);
                w.Write(columns.Count);
                foreach (var c in columns)
                {
                    w.Write(c.Front.x);
                    w.Write(c.Front.y);
                    w.Write((byte)c.Kind);
                    w.Write(c.Depth);
                }
            }
            foreach (var old in Files().Skip(KeptFiles))
            {
                try { File.Delete(old); }
                catch (Exception ex) { Mod.log.Warn($"Zoning: could not delete old zoning file {old}: {ex.Message}"); }
            }
            return path;
        }

        /// <summary>Saved zoning files, newest first.</summary>
        public static List<string> Files() =>
            Directory.Exists(Folder)
                ? Directory.GetFiles(Folder, "zoning-*.bin").OrderByDescending(f => File.GetLastWriteTimeUtc(f)).ToList()
                : new List<string>();

        public static List<ZoneColumnRecord> Load(string path, out int flags)
        {
            flags = 0;
            using var r = new BinaryReader(File.OpenRead(path));
            if (r.ReadUInt32() != FileMagic)
                return null;
            var version = r.ReadInt32();
            if (version < 1 || version > FileVersion)
                return null;
            if (version >= 2)
                flags = r.ReadInt32();
            var count = r.ReadInt32();
            var list = new List<ZoneColumnRecord>(count);
            for (var i = 0; i < count; i++)
                list.Add(new ZoneColumnRecord { Front = new float2(r.ReadSingle(), r.ReadSingle()), Kind = (OsmZoneKind)r.ReadByte(), Depth = r.ReadByte() });
            return list;
        }
    }
}
