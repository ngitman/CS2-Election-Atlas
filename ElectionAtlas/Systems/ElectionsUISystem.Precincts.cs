using System;
using Colossal.UI.Binding;
using ElectionAtlas.Model;

namespace ElectionAtlas.Systems
{
    /// <summary>
    /// The map legend's Districts / Precincts switch. A live election gets precincts once the count is final.
    /// </summary>
    public partial class ElectionsUISystem
    {
        private ElectionMapSystem m_Map;
        private RawValueBinding m_PrecinctMapBinding;
        /// <summary>The player's choice of layer, kept while they switch elections; one without precincts shows districts.</summary>
        private bool m_ShowPrecincts;
        private ElectionSnapshot m_PrecinctElection;
        private PrecinctMapPreview m_ElectionPrecinctMap;
#if DEV_TOOLS
        private PrecinctMapPreview m_DebugPrecinctMap;
#endif

        internal PrecinctMapPreview VisiblePrecincts => MapView && m_ShowPrecincts && !LiveCountInProgress ? m_Map.PrecinctPreview : null;

        private bool LiveCountInProgress => ReplayActive && (m_LiveElection != null || m_LiveElectionDay.HasValue);

        private void BindPrecinctMap()
        {
            m_Map = World.GetOrCreateSystemManaged<ElectionMapSystem>();
            AddBinding(m_PrecinctMapBinding = new RawValueBinding(kGroup, "precinctMap", Guarded("precinctMap", w => w.PrecinctMap(m_Map.PrecinctPreview, m_ShowPrecincts))));
            AddBinding(new TriggerBinding<string>(kGroup, "setMapLayer", SetMapLayer));
        }

        private void SetMapLayer(string layer)
        {
            m_ShowPrecincts = layer == "precincts" && MapView && !LiveCountInProgress && m_Map.PrecinctPreview != null;
            m_PrecinctMapBinding.Update();
        }

        private void RefreshPrecinctMap()
        {
            if (!MapView) return;
            var election = m_Replay?.Night.Snapshot ?? ShownElection;
            if (LiveCountInProgress || election?.Precincts.Count == 0) election = null;
            if (election != null && election != m_PrecinctElection)
            {
                m_PrecinctElection = election;
                try { m_ElectionPrecinctMap = PrecinctMapPreview.ForElection(election); }
                catch (Exception e)
                {
                    m_ElectionPrecinctMap = null;
                    Mod.Log.Error(e, $"Couldn't open the precinct map for election #{election.Number}");
                }
            }

            var map = election != null ? m_ElectionPrecinctMap : null;
#if DEV_TOOLS
            if (m_Replay == null && m_DebugPrecinctMap != null) map = m_DebugPrecinctMap;
#endif
            if (map == m_Map.PrecinctPreview) return;
            m_Map.SetPrecinctPreview(map);
            m_PrecinctMapBinding.Update();
        }

#if DEV_TOOLS
        /// <summary>Hands the map a precinct map and opens the panel's map view on it; null takes it away.</summary>
        internal void ShowPrecinctMap(PrecinctMapPreview preview)
        {
            m_DebugPrecinctMap = preview;
            if (preview != null)
            {
                if (!m_PanelOpen.value) OpenPanel();
                m_MapView.Update(true);
            }
            RefreshPrecinctMap();
            SetMapLayer(preview != null ? "precincts" : "districts");
        }
#endif

        /// <summary>Leaving a city takes its precinct map with it (the map system drops the preview itself).</summary>
        private void ResetPrecinctMap()
        {
            m_PrecinctElection = null;
            m_ElectionPrecinctMap = null;
#if DEV_TOOLS
            m_DebugPrecinctMap = null;
#endif
            m_Map.SetPrecinctPreview(null);
            m_ShowPrecincts = false;
            m_PrecinctMapBinding.Update();
        }
    }
}
