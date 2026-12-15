#if DEV_TOOLS
using Colossal.Serialization.Entities;
using Game;

namespace ElectionAtlas.Systems
{
    /// <summary>
    /// Dev builds only: puts the panel back as it was after a hot reload. The bindings are new then and start from their
    /// defaults, so the values the UI must not see change are copied into fields that are carried over. The rest (which
    /// election, the live Election Day, a notice, the party editor's draft) is carried where it's declared.
    /// Not carried: the map's Precincts layer, which goes back to Districts.
    /// </summary>
    public partial class ElectionsUISystem
    {
        [KeepOnReload] private bool m_KeptPanelOpen;
        [KeepOnReload] private bool m_KeptMapView;
        [KeepOnReload] private int m_KeptCitySession; // the UI builds the panel anew when this changes

        private void KeepBindingValues()
        {
            m_KeptPanelOpen = m_PanelOpen.value;
            m_KeptMapView = m_MapView.value;
            m_KeptCitySession = m_CitySession.value;
        }

        /// <summary>A hot reload replays this for the open city, before the UI sees the new bindings. After a real load the
        /// kept values are the current ones (OnGamePreload closed the panel), so nothing changes.</summary>
        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            m_CitySession.Update(m_KeptCitySession);
            m_PanelOpen.Update(m_KeptPanelOpen);
            m_MapView.Update(m_KeptMapView);
            SyncLiveButton();
            SyncGovernmentState();
        }
    }
}
#endif
