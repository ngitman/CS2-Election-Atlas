using Colossal.UI.Binding;
using ElectionAtlas.Model;
using Game.Buildings;
using Game.UI.InGame;
using Unity.Entities;

namespace ElectionAtlas.Systems
{
    /// <summary>
    /// The "Precinct" section in the game's own info panel while the map shows precincts: the precinct of the selected
    /// building, or the one clicked on the map (<see cref="PrecinctPickSystem"/>), with its result in the same rows a
    /// district's Election section uses. The map highlights the precinct while it's selected.
    /// The UI renders it by this class's full name (registered in the UI module's selectedInfoSectionComponents).
    /// </summary>
    public partial class PrecinctElectionSection : InfoSectionBase
    {
        private ElectionsUISystem m_ElectionUI;
        private ElectionMapSystem m_Map;

        // Which precinct the selection is in, worked out once per selection and precinct map (not every frame).
        private Entity m_ResolvedFor;
        private PrecinctMapPreview m_ResolvedPreview;
        private int m_Precinct = -1;
        private bool m_Reported;

        // The last precinct clicked on the map itself, and the district selected to stand for it.
        private Entity m_PickedDistrict;
        private PrecinctMapPreview m_PickedPreview;
        private int m_PickedPrecinct = -1;

        private DistrictView m_View;
        private Party[] m_Parties;
        private string m_Caption;

        protected override string group => nameof(PrecinctElectionSection);

        protected override void OnCreate()
        {
            base.OnCreate();
            m_ElectionUI = World.GetOrCreateSystemManaged<ElectionsUISystem>();
            m_Map = World.GetOrCreateSystemManaged<ElectionMapSystem>();
            m_InfoUISystem.AddMiddleSection(this);
        }

        protected override void OnDestroy()
        {
            InfoPanelSections.RemoveMiddle(m_InfoUISystem, this);
            base.OnDestroy();
        }

        protected override void Reset()
        {
            m_View = null;
            m_Parties = null;
            m_Caption = null;
        }

        /// <summary>A click on the map named this precinct, with its district selected to stand for it; Entity.Null when
        /// the click selected something itself.</summary>
        internal void Pick(Entity district, int precinct, PrecinctMapPreview preview)
        {
            m_PickedDistrict = district;
            m_PickedPrecinct = precinct;
            m_PickedPreview = preview;
            m_ResolvedFor = Entity.Null; // the same district may stand for another precinct now
        }

        /// <summary>The district is selected only to stand for a clicked precinct, so its own Election section makes way.</summary>
        internal bool StandsForPrecinct(Entity district) =>
            district != Entity.Null && district == m_PickedDistrict && m_PickedPreview == m_ElectionUI.VisiblePrecincts;

        protected override void OnUpdate()
        {
            base.OnUpdate();
            var e = selectedEntity;
            var preview = m_ElectionUI.VisiblePrecincts;
            bool layerChanged = preview != m_ResolvedPreview;
            bool selectionChanged = e != m_ResolvedFor;
            if (selectionChanged || layerChanged)
            {
                m_ResolvedFor = e;
                m_ResolvedPreview = preview;
                m_Precinct = preview == null ? -1 : PrecinctOf(preview, e);
            }
            bool reported = m_Precinct >= 0 && preview.IsReported(m_Precinct, m_ElectionUI.MapReplay);
            if (reported != m_Reported || selectionChanged || layerChanged)
            {
                m_Map.HighlightPrecinct(reported ? m_Precinct : -1, e);
                if (layerChanged || !selectionChanged) m_InfoUISystem.RequestUpdate();
                m_Reported = reported;
            }
            visible = reported;
        }

        /// <summary>A home through the plan (exact), another building by the shape it stands in, a district only while it
        /// stands for a clicked precinct. Anything else (people, vehicles, streets) has no precinct.</summary>
        private int PrecinctOf(PrecinctMapPreview preview, Entity e)
        {
            if (StandsForPrecinct(e)) return m_PickedPrecinct;
            if (!EntityManager.HasComponent<Building>(e)) return -1;
            if (preview.HomePrecinct(e.Index, out int home)) return home;
            if (!EntityManager.HasComponent<Game.Objects.Transform>(e)) return -1;
            var position = EntityManager.GetComponentData<Game.Objects.Transform>(e).m_Position;
            return preview.PrecinctAt(position.x, position.z);
        }

        protected override void OnProcess()
        {
            var preview = m_ResolvedPreview;
            if (preview == null || !m_Reported) return;
            m_View = preview.Views[m_Precinct];
            m_Parties = preview.ElectionParties;
            m_Caption = preview.Caption;
        }

        /// <summary>Always the same properties, null where there's nothing (see the rule in UiWriters).</summary>
        public override void OnWriteProperties(IJsonWriter writer)
        {
            bool safe = false;
#if DEV_TOOLS
            safe = !Dev.ShapeGuard.Check("precinct section", w =>
            {
                w.TypeBegin("ElectionAtlas.PrecinctSectionCheck");
                WriteProperties(w, false);
                w.TypeEnd();
            });
#endif
            WriteProperties(writer, safe);
        }

        private void WriteProperties(IJsonWriter writer, bool nullsOnly)
        {
            var view = nullsOnly || !m_Reported ? null : m_View;
            writer.Prop("hasData", view != null);
            writer.Prop("caption", view != null ? m_Caption ?? "" : "");
            writer.PropertyName("precinct");
            if (view != null) writer.District(view); else writer.WriteNull();
            writer.PartyList("parties", view != null && m_Parties != null ? m_Parties : System.Array.Empty<Party>());
        }
    }
}
