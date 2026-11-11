using System;
using System.Collections.Generic;
using Game.Prefabs;
using Game.Simulation;

namespace cs2_osm_importer
{
    /// <summary>
    /// A saved map loses the zoning Generate put on it (see ZoneCells), so a new city zones itself from the zoning
    /// file Generate wrote: the newest file whose columns sit on this city's zone blocks. Map tiles the city has not
    /// bought block zoning, so only the starting tiles take it; when the map was generated with "Unlock all tiles",
    /// every tile is unlocked first (the game's own MapTilePurchaseSystem.UnlockMapTiles) and the zoning waits for the
    /// cells to take the unlocked tiles in.
    /// </summary>
    public partial class OsmCityStartSystem
    {
        // After the junction refresh and the tram lane rebuild, once the zone blocks' cells are settled again.
        private const int ZoningDelayFrames = 60;
        // After unlocking the tiles, for the cells under them to unblock.
        private const int UnlockSettleFrames = 60;
        // A file is this map's when this share of its columns has a zone block column at its position.
        private const float ZoningMinMatch = 0.8f;
        private int _framesUntilZoning = -1;
        private int _framesUntilZoningAfterUnlock = -1;
        private List<ZoneColumnRecord> _pendingZoning;
        private string _pendingZoningFile;
        private float _pendingZoningShare;

        private void FindSavedZoning()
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
                    var columns = ZoneCells.Load(file, out var flags);
                    if (columns == null || columns.Count == 0)
                        continue;
                    var share = ZoneCells.MatchShare(EntityManager, blocks, columns);
                    if (share < ZoningMinMatch)
                        continue;
                    _pendingZoning = columns;
                    _pendingZoningFile = System.IO.Path.GetFileName(file);
                    _pendingZoningShare = share;
                    if ((flags & ZoneCells.FlagUnlockAllTiles) != 0)
                    {
                        World.GetOrCreateSystemManaged<MapTilePurchaseSystem>().UnlockMapTiles();
                        Mod.log.Info($"New city: unlocked every map tile ({_pendingZoningFile} was generated with Unlock all tiles).");
                        _framesUntilZoningAfterUnlock = UnlockSettleFrames;
                        return;
                    }
                    ApplyPendingZoning();
                    return;
                }
                Mod.log.Info($"New city: none of the {files.Count} zoning files from Generate matches this map's roads; no zoning applied.");
            }
            catch (Exception ex)
            {
                Mod.log.Error(ex);
            }
        }

        private void ApplyPendingZoning()
        {
            try
            {
                if (_pendingZoning == null)
                    return;
                using var blocks = ZoneCells.QueryBlocks(EntityManager);
                var zoneTypes = ZoneCells.ResolveZoneTypes(EntityManager, World.GetOrCreateSystemManaged<PrefabSystem>());
                var counts = ZoneCells.Apply(EntityManager, blocks, _pendingZoning, zoneTypes, out var notFound, out var touched);
                var total = 0;
                foreach (var n in counts.Values)
                    total += n;
                if (total > 0 || touched > 0)
                    Mod.log.Info($"New city: zoned {total} cells in {touched} blocks from {_pendingZoningFile} " +
                                 $"({_pendingZoning.Count} columns, {_pendingZoningShare:P0} of them on this map's roads, {notFound} not found; " +
                                 "map tiles not yet bought keep their cells unzoned).");
            }
            catch (Exception ex)
            {
                Mod.log.Error(ex);
            }
            finally
            {
                _pendingZoning = null;
            }
        }
    }
}
