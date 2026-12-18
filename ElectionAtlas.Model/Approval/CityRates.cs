namespace ElectionAtlas.Model.Approval
{
    /// <summary>
    /// The city's unemployment and homelessness, as the game counts them. Just after a city loads, the game's counter reads
    /// zero, or the last city's numbers, until it has counted this one. The numbers saved with the city stand until then.
    /// </summary>
    public sealed class CityRates
    {
        /// <summary>Simulation frames the game gets to count a city it has just loaded, about 4 seconds at normal speed. It
        /// counts every 16 frames, and a mod may make that four times rarer.</summary>
        public const uint SettleFrames = 256;

        private uint m_LoadedAt;

        /// <summary>In percent; negative when unknown.</summary>
        public float Unemployment { get; private set; } = -1f;
        public float Homelessness { get; private set; } = -1f;

        /// <summary>A city has loaded: takes the numbers its save holds.</summary>
        /// <param name="residents">How many people the numbers are about; 0 when nobody has been counted.</param>
        public void Loaded(uint frame, int residents, float unemployment, float homelessness)
        {
            m_LoadedAt = frame;
            Take(residents, unemployment, homelessness);
        }

        /// <summary>Takes the counter's numbers, unless it can't have counted this city yet.</summary>
        public void Read(uint frame, int residents, float unemployment, float homelessness)
        {
            if (unchecked(frame - m_LoadedAt) >= SettleFrames) Take(residents, unemployment, homelessness);
        }

        private void Take(int residents, float unemployment, float homelessness)
        {
            Unemployment = residents > 0 ? unemployment : -1f;
            Homelessness = residents > 0 ? homelessness : -1f;
        }
    }
}
