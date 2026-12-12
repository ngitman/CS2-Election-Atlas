using System;
using System.Collections;
using System.Reflection;
using Game.UI.InGame;

namespace ElectionAtlas.Systems
{
    /// <summary>
    /// Takes a section out of the game's info panel again. SelectedInfoUISystem has AddMiddleSection but no way to remove
    /// one, and it updates and writes every section in its private list, so a section destroyed by a hot reload would stay
    /// in the panel beside the new build's. Only a hot reload (or quitting) destroys sections; players never get here
    /// while the panel is in use.
    /// </summary>
    internal static class InfoPanelSections
    {
        private static readonly FieldInfo s_MiddleSections =
            typeof(SelectedInfoUISystem).GetField("m_MiddleSections", BindingFlags.Instance | BindingFlags.NonPublic);

        /// <summary>Never throws: if a game update renames the list, it says so and the old section stays until a restart.</summary>
        public static void RemoveMiddle(SelectedInfoUISystem panel, InfoSectionBase section)
        {
            if (panel == null) return;
            try
            {
                if (s_MiddleSections?.GetValue(panel) is IList sections) sections.Remove(section);
                else Mod.Log.Warn($"The info panel's section list wasn't found, so {section.GetType().Name} stays in it until the game restarts");
            }
            catch (Exception e)
            {
                Mod.Log.Warn(e, $"{section.GetType().Name} couldn't be taken out of the info panel; it stays until the game restarts");
            }
        }
    }
}
