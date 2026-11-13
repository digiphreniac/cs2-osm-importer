using Colossal.Serialization.Entities;
using Game;
using Game.UI.Editor;

namespace cs2_osm_importer
{
    /// <summary>
    /// After Generate, the editor's hierarchy panel (Game.UI.Editor.EditorHierarchyUISystem) holds hundreds of thousands
    /// of items and a prefab cache from the editor session. Starting a city in the same session, its pending filter pass
    /// read that stale cache and threw ("ArgumentOutOfRangeException ... EditorHierarchyUISystem"), and the error dialog
    /// paused the new city. The panel only exists in the editor, so it is switched off while anything but the editor
    /// loads, and back on for the editor.
    /// </summary>
    public partial class OsmCityStartSystem
    {
        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            var hierarchy = World.GetExistingSystemManaged<EditorHierarchyUISystem>();
            if (hierarchy != null)
                hierarchy.Enabled = mode == GameMode.Editor;
        }
    }
}
