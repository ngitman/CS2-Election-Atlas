using System;

namespace ElectionAtlas
{
    /// <summary>
    /// For development only: what survives when the hot reloader (Cimworks, github.com/ngitman/cimworks) swaps in a new
    /// build while the game runs. It finds this attribute by name, so the mod needs nothing from it, and players' games
    /// never read it.
    ///
    /// On a field or property of a system, its value goes into the new build's instance. On a whole system, every field
    /// that can be carried. On any other class, the class stays the one from startup, data and code.
    ///
    /// Mark what can't be rebuilt: the open city's election state and what the player is looking at. Don't mark a member
    /// that holds one of this mod's own classes: it's a different class in the new build, so it would be left out. And
    /// don't mark a whole system that has such a member (a VoterReader, say): when a first reload fails and the build from
    /// startup comes back, the class is the same again, and the old system's disposed reader would replace the new one.
    /// </summary>
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Field | AttributeTargets.Property)]
    internal sealed class KeepOnReloadAttribute : Attribute
    {
    }
}
