using System;
using Game.Prefabs;

namespace cs2_osm_importer
{
    /// <summary>
    /// A saved map loses the zoning Generate put on it (see ZoneCells), so a new city zones itself from the zoning
    /// file Generate wrote: the newest file whose columns sit on this city's zone blocks.
    /// </summary>
    public partial class OsmCityStartSystem
    {
        // After the junction refresh and the tram lane rebuild, once the zone blocks' cells are settled again.
        private const int ZoningDelayFrames = 60;
        // A file is this map's when this share of its columns has a zone block column at its position.
        private const float ZoningMinMatch = 0.8f;
        private int _framesUntilZoning = -1;

        private void ApplySavedZoning()
        {
            try
            {
                var files = ZoneCells.Files();
                if (files.Count == 0)
                    return;
                using var blocks = ZoneCells.QueryBlocks(EntityManager);
                if (blocks.Length == 0)
                    return;
                foreach (var file in files)
                {
                    var columns = ZoneCells.Load(file);
                    if (columns == null || columns.Count == 0)
                        continue;
                    var share = ZoneCells.MatchShare(EntityManager, blocks, columns);
                    if (share < ZoningMinMatch)
                        continue;
                    var zoneTypes = ZoneCells.ResolveZoneTypes(EntityManager, World.GetOrCreateSystemManaged<PrefabSystem>());
                    var counts = ZoneCells.Apply(EntityManager, blocks, columns, zoneTypes, out var notFound, out var touched);
                    var total = 0;
                    foreach (var n in counts.Values)
                        total += n;
                    Mod.log.Info($"New city: zoned {total} cells in {touched} blocks from {System.IO.Path.GetFileName(file)} " +
                                 $"({columns.Count} columns, {share:P0} of them on this map's roads, {notFound} not found).");
                    return;
                }
                Mod.log.Info($"New city: none of the {files.Count} zoning files from Generate matches this map's roads; no zoning applied.");
            }
            catch (Exception ex)
            {
                Mod.log.Error(ex);
            }
        }
    }
}
