namespace cs2_osm_importer
{
    /// <summary>
    /// Public transport from OSM (the "Public transport (advanced)" generate option, OsmParser.Transit): stops and
    /// stations placed on the finished streets and tracks, and the lines handed to the city.
    ///
    /// Work in progress. The plan, in the order the steps will land:
    ///   1. Bus and tram stops: the vanilla stop object on the nearest street (or tram track) edge of the right side,
    ///      like the game's own stop tool places it.
    ///   2. Train and subway stations: the vanilla station whose platform track lines up with the imported track,
    ///      fitted like the service buildings (OsmImportSystem.Services).
    ///   3. Lines: a map does not carry transport lines, so Generate writes the OSM lines (their stops in order) to a
    ///      file beside the zoning file (ZoneCells), and a city started on the map creates them (OsmCityStartSystem).
    ///
    /// For now the step only reports what OSM maps, so the toggle can be tried on real extracts.
    /// </summary>
    public partial class OsmImportSystem
    {
        private bool _transitReported;

        private void ResetTransitState()
        {
            _transitReported = false;
        }

        /// <summary>True while the step has work for a later frame (never yet).</summary>
        private bool ProcessTransitStep()
        {
            var o = _activeGenerateOptions;
            if (_transitReported || o == null || !o.GenerateTransit || _document == null)
                return false;
            _transitReported = true;
            Mod.log.Info($"{OsmParser.TransitSummary(_document)}. Placing stops (selected: {o.TransitStops}) and creating " +
                         $"lines (selected: {o.TransitLines}) is not built yet.");
            return false;
        }
    }
}
