using Game.Simulation;

namespace cs2_osm_importer
{
    /// <summary>
    /// The game's NetXPSystem runs in the editor too (ModificationEnd phase) and queues XP for every network edge
    /// created, but XPSystem only spends the queue in a running city. A city started on the map in the same session
    /// then got the XP of every generated road, line and pipe at once (Milestone 7 on full Seattle, its popup pausing
    /// the city). Generate and Delete Generated empty the queue in the editor.
    /// </summary>
    public partial class OsmImportSystem
    {
        private void DrainEditorXP()
        {
            if (Game.SceneFlow.GameManager.instance == null || Game.SceneFlow.GameManager.instance.gameMode != Game.GameMode.Editor)
                return;
            var xp = World.GetExistingSystemManaged<XPSystem>();
            if (xp == null)
                return;
            var queue = xp.GetQueue(out var writers);
            writers.Complete();
            var count = queue.Count;
            queue.Clear();
            if (count > 0)
                Mod.log.Info($"Editor XP: {count} queued network XP gains cleared (they would all count in the next city started this session).");
        }
    }
}
