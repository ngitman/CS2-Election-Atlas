#if DEV_TOOLS
namespace ElectionAtlas.Systems
{
    /// <summary>
    /// Dev builds only: what the autotest (Dev/DevCommandsSystem.AutoTest.cs) presses and reads in the panel. Each press goes
    /// through the same method the panel's own trigger calls.
    /// </summary>
    public partial class ElectionsUISystem
    {
        /// <summary>The live election button beside Chirper is showing.</summary>
        internal bool DevLiveButtonShown => m_LiveButton.value;

        /// <summary>Opens the panel and its map view, as the toolbar button and then Map do; false closes the panel.</summary>
        internal void DevShowMap(bool show)
        {
            if (!show)
            {
                ClosePanel();
                return;
            }
            if (!m_PanelOpen.value) OpenPanel();
            m_MapView.Update(true);
        }

        /// <summary>The replay's Close button.</summary>
        internal void DevCloseReplay() => CloseReplay();

        internal void DevSetMapLayer(string layer) => SetMapLayer(layer);
        internal void DevMarkReplayLive() => BeginLiveElection();
        internal void DevFinishReplay() => SkipToFinal();
    }
}
#endif
