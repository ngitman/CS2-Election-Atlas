using Colossal.Mathematics;
using Game;
using Game.Areas;
using Game.Common;
using Game.Rendering;
using Game.Simulation;
using Game.Tools;
using Game.UI.InGame;
using Unity.Entities;
using Unity.Mathematics;
using UnityEngine.InputSystem;

namespace ElectionAtlas.Systems
{
    /// <summary>
    /// Makes precincts clickable on the map. The game's default tool can select buildings, vehicles, people, icons and
    /// name labels, but not bare ground, roads or district areas: such a click clears the selection. While the map shows
    /// precincts, that click selects the district under the cursor and names the precinct there to
    /// <see cref="PrecinctElectionSection"/>. Runs right before the info panel's system, so the panel never sees the
    /// cleared selection in between. Only a click costs anything (one terrain raycast).
    /// </summary>
    public partial class PrecinctPickSystem : GameSystemBase
    {
        private ElectionsUISystem m_UI;
        private PrecinctElectionSection m_Section;
        private SelectedInfoUISystem m_Info;
        private ToolSystem m_Tool;
        private DefaultToolSystem m_DefaultTool;
        private ToolRaycastSystem m_Raycast;
        private CameraUpdateSystem m_Camera;
        private TerrainSystem m_Terrain;
        private KeepCameraSystem m_KeepCamera;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_UI = World.GetOrCreateSystemManaged<ElectionsUISystem>();
            m_Section = World.GetOrCreateSystemManaged<PrecinctElectionSection>();
            m_Info = World.GetOrCreateSystemManaged<SelectedInfoUISystem>();
            m_Tool = World.GetOrCreateSystemManaged<ToolSystem>();
            m_DefaultTool = World.GetOrCreateSystemManaged<DefaultToolSystem>();
            m_Raycast = World.GetOrCreateSystemManaged<ToolRaycastSystem>();
            m_Camera = World.GetOrCreateSystemManaged<CameraUpdateSystem>();
            m_Terrain = World.GetOrCreateSystemManaged<TerrainSystem>();
            m_KeepCamera = World.GetOrCreateSystemManaged<KeepCameraSystem>();
        }

        protected override void OnUpdate()
        {
            var preview = m_UI.VisiblePrecincts;
            if (preview == null || Mouse.current == null || !Mouse.current.leftButton.wasPressedThisFrame) return;
            // The same conditions under which the default tool handles the click (the flag is set over the UI).
            if (m_Tool.activeTool != m_DefaultTool || (m_Raycast.raycastFlags & (RaycastFlags.DebugDisable | RaycastFlags.UIDisable)) != 0) return;

            // Tools ran earlier this frame: something selected means the click hit it (a building, or a district's name).
            if (m_Tool.selected != Entity.Null)
            {
                m_Section.Pick(Entity.Null, -1, null);
                m_Info.RequestUpdate();
                return;
            }

            if (!m_Camera.TryGetViewer(out var viewer)) return;
            var line = ToolRaycastSystem.CalculateRaycastLine(viewer.camera);
            var heights = m_Terrain.GetHeightData(true);
            if (!TerrainUtils.Raycast(ref heights, line, false, out float t, out _, out _)) return;
            var point = MathUtils.Position(line, t);
            int precinct = preview.PrecinctAt(point.x, point.z);
            if (precinct < 0) return; // outside every precinct: an ordinary click on nothing

            var district = DistrictKey.ToEntity(preview.DistrictIds[precinct]);
            if (!EntityManager.Exists(district) || !EntityManager.HasComponent<District>(district)) return; // deleted since the preview
            m_Section.Pick(district, precinct, preview);
            if (m_Info.selectedEntity != district) m_KeepCamera.Enabled = true; // the info panel glides to a newly selected district
            m_Tool.selected = district;
            m_Info.RequestUpdate(); // also when it's the same district again, in another precinct
#if DEV_TOOLS
            Mod.Log.Info($"[precinct map] clicked {preview.Views[precinct].Name} at ({point.x:0}, {point.z:0})");
#endif
        }
    }

    /// <summary>
    /// Since 1.7 the info panel glides the camera onto a district as it becomes the selection. A precinct click selects
    /// its district only to stand for the precinct, so the camera should stay where the player clicked. Runs right after
    /// the info panel's system, for one frame after such a click, and replaces that glide with a zero-length one to where
    /// the camera already is (the controller has no public way to stop a glide).
    /// </summary>
    public partial class KeepCameraSystem : GameSystemBase
    {
        private CameraUpdateSystem m_Camera;

        protected override void OnCreate()
        {
            base.OnCreate();
            m_Camera = World.GetOrCreateSystemManaged<CameraUpdateSystem>();
            Enabled = false;
        }

        protected override void OnUpdate()
        {
            Enabled = false;
            var camera = m_Camera.gamePlayController;
            if (camera == null || !ReferenceEquals(m_Camera.activeCameraController, camera)) return;
            float3 pivot = camera.pivot;
            // Bounds far wider than any zoom: the glide's target zoom is the current one, its target pivot the current one.
            camera.GlideToBounds(new Bounds3(pivot - 1e6f, pivot + 1e6f), pivot, 0f);
        }
    }
}
