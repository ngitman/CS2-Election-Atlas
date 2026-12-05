using Colossal.UI.Binding;

namespace ElectionAtlas.Systems
{
    /// <summary>
    /// The map legend's Districts / Precincts switch. The switch appears only when there is a precinct map to show (for
    /// now the Debug "Preview precinct map"); the binding has one fixed shape (ElectionAtlas.PrecinctMap).
    /// </summary>
    public partial class ElectionsUISystem
    {
        private ElectionMapSystem m_Map;
        private RawValueBinding m_PrecinctMapBinding;
        private bool m_ShowPrecincts;

        /// <summary>The precinct map on screen, or null when the map shows districts. The map's drawing, clicks and the info
        /// panel all go by this one rule: while a replay is open (the legend shows it too), the map is the replay's
        /// districts, blank until they report.</summary>
        internal PrecinctMapPreview VisiblePrecincts => MapView && m_ShowPrecincts && m_Replay == null ? m_Map.PrecinctPreview : null;

        private void BindPrecinctMap()
        {
            m_Map = World.GetOrCreateSystemManaged<ElectionMapSystem>();
            AddBinding(m_PrecinctMapBinding = new RawValueBinding(kGroup, "precinctMap", Guarded("precinctMap", w => w.PrecinctMap(m_Map.PrecinctPreview, m_ShowPrecincts))));
            AddBinding(new TriggerBinding<string>(kGroup, "setMapLayer", SetMapLayer));
        }

        private void SetMapLayer(string layer)
        {
            m_ShowPrecincts = layer == "precincts" && m_Map.PrecinctPreview != null;
            m_PrecinctMapBinding.Update();
        }

        /// <summary>Hands the map a precinct map and opens the panel's map view on it; null takes it away.</summary>
        internal void ShowPrecinctMap(PrecinctMapPreview preview)
        {
            m_Map.SetPrecinctPreview(preview);
            m_ShowPrecincts = preview != null;
            m_PrecinctMapBinding.Update();
            if (preview == null) return;
            if (!m_PanelOpen.value) OpenPanel();
            m_MapView.Update(true);
        }

        /// <summary>Leaving a city takes its precinct map with it (the map system drops the preview itself).</summary>
        private void ResetPrecinctMap()
        {
            m_ShowPrecincts = false;
            m_PrecinctMapBinding.Update();
        }
    }
}
