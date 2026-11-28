using System;
using System.Collections.Generic;
using Game.Tools;
using Game.Prefabs;
using Unity.Entities;
using Unity.Jobs;

namespace cs2_osm_importer
{
    public partial class OsmImportToolSystem : ToolBaseSystem
    {
        public override string toolID => Mod.ToolId;
        // public override string toolID => "OSM Import Tool";

        public override PrefabBase GetPrefab() => null;

        public override bool TrySetPrefab(PrefabBase prefab) => false;

        protected override void OnCreate()
        {
            base.OnCreate();
        }

        protected override void OnStartRunning()
        {
            base.OnStartRunning();
            Mod.log.Info("OSM Import Tool activated.");
        }

        // Creating definitions that only a tool apply makes permanent (transport lines: GenerateRoutesSystem always makes
        // Temp routes, and ApplyRoutesSystem only runs when the active tool applies). RunAndApply makes this tool active
        // and, for each step in turn, creates its definitions in this tool's update (clearing any old preview), waits a
        // few frames for the game to build the Temp entities, and applies them as the route tool does; then it hands back
        // to the tool that was active.
        //
        // One step must hold one route: GenerateRoutesSystem fills every new route's waypoints from all Temp waypoints
        // by index (it only ever expects the route tool's single route), so two routes in one frame write past the end of
        // the shorter one's buffer, which kills the game with no log (ECS safety checks are off in the shipped game).
        private const int ApplyWaitFrames = 4;
        private int _applyStage = -1;
        private int _stepIndex;
        private IReadOnlyList<Action> _steps;
        private Action _onApplied;
        private ToolBaseSystem _returnTool;

        internal bool IsApplying => _applyStage >= 0;

        internal bool RunAndApply(IReadOnlyList<Action> steps, Action onApplied)
        {
            if (_applyStage >= 0 || steps == null || steps.Count == 0)
                return false;
            var toolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
            _returnTool = toolSystem.activeTool;
            _steps = steps;
            _stepIndex = 0;
            _onApplied = onApplied;
            _applyStage = 0;
            toolSystem.activeTool = this;
            return true;
        }

        protected override JobHandle OnUpdate(JobHandle inputDeps)
        {
            if (_applyStage < 0)
                return base.OnUpdate(inputDeps);
            if (_applyStage == 0)
            {
                applyMode = ApplyMode.Clear;
                try { _steps[_stepIndex]?.Invoke(); }
                catch (Exception ex) { Mod.log.Error(ex); }
            }
            else if (_applyStage < ApplyWaitFrames)
            {
                applyMode = ApplyMode.None;
            }
            else if (_applyStage == ApplyWaitFrames)
            {
                applyMode = ApplyMode.Apply;
            }
            else
            {
                applyMode = ApplyMode.None;
                if (++_stepIndex < _steps.Count)
                {
                    _applyStage = 0;
                    return inputDeps;
                }
                _applyStage = -1;
                var done = _onApplied;
                _steps = null;
                _onApplied = null;
                var toolSystem = World.GetOrCreateSystemManaged<ToolSystem>();
                if (toolSystem.activeTool == this)
                    toolSystem.activeTool = _returnTool ?? World.GetOrCreateSystemManaged<DefaultToolSystem>();
                try { done?.Invoke(); }
                catch (Exception ex) { Mod.log.Error(ex); }
                return inputDeps;
            }
            _applyStage++;
            return inputDeps;
        }

        protected override void OnStopRunning()
        {
            Mod.log.Info("OSM Import Tool deactivated.");
            base.OnStopRunning();
        }
    }
}
