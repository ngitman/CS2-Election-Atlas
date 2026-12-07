using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Precincts;
using Unity.Collections;

namespace ElectionAtlas.Systems
{
    public partial class ElectionSystem
    {
        private PrecinctInputReader m_PrecinctInput;
        private Task<PreparedPrecincts> m_CensusPrecincts;
        private uint? m_PreparedDistrictGeometry;
        private uint? m_CensusDistrictGeometry;
        private readonly List<(ElectionSnapshot Election, Task<PrecinctSnapshot[]> Results)> m_PrecinctCounts =
            new List<(ElectionSnapshot, Task<PrecinctSnapshot[]>)>();

        private uint DistrictGeometryVersion()
        {
            var nodes = EntityManager.GetBufferTypeHandle<Game.Areas.Node>(true);
            using var chunks = m_DistrictQuery.ToArchetypeChunkArray(Allocator.Temp);
            uint version = 2166136261u;
            foreach (var chunk in chunks)
            {
                version = (version ^ (uint)chunk.Count) * 16777619u;
                version = (version ^ chunk.GetOrderVersion()) * 16777619u;
                version = (version ^ chunk.GetChangeVersion(ref nodes)) * 16777619u;
            }
            return version;
        }

        // Take precinct inputs on the normal census cadence, after a district edit or ahead of an election.
        private bool RecordPrecinctHomes(int month) => !m_DistrictQuery.IsEmptyIgnoreFilter &&
            (m_PendingElection || m_PreparedDistrictGeometry != DistrictGeometryVersion() ||
                ElectionSchedule.IsDue(month + 1, Ledger.NextElectionMonth));

        private Task<PreparedPrecincts> PreparePrecincts(GroupTable table, DistrictInfo[] districts)
        {
            var homes = m_Reader.TakeHomes();
            if (homes == null || table.TotalVoters == 0 || districts.Length <= 1) return null;
            try
            {
                var version = DistrictGeometryVersion();
                var input = m_PrecinctInput.Capture(homes, districts, out string timing);
                m_PreparedDistrictGeometry = version;
                Mod.DevLog($"[precincts] inputs captured: {timing}");
                // The planner works entirely on the copied data and can finish while the simulation runs.
                return Task.Run(() =>
                {
                    try { return PreparedPrecincts.Build(input); }
                    catch (Exception e)
                    {
                        Mod.Log.Error(e, "Precinct boundaries couldn't be prepared; district elections continue");
                        return null;
                    }
                });
            }
            catch (Exception e)
            {
                Mod.Log.Error(e, "Precinct inputs couldn't be read; district elections continue");
                return null;
            }
        }

        private void QueuePrecinctCount(Task<PreparedPrecincts> preparation, ElectionWithRates election,
            ElectionSnapshot snapshot, MapTint tint)
        {
            if (preparation == null) return;
            m_PrecinctCounts.Add((snapshot, Task.Run(async () =>
            {
                try
                {
                    var prepared = await preparation.ConfigureAwait(false);
                    return prepared?.Count(election, snapshot, tint);
                }
                catch (Exception e)
                {
                    Mod.Log.Error(e, $"Precinct results couldn't be prepared for election #{snapshot.Number}");
                    return null;
                }
            })));
        }

        /// <summary>Attaches only results for the current city's archive. A save includes counts still in progress.</summary>
        internal void CollectPrecinctCounts(bool wait = false)
        {
            var archive = Ledger.Archive;
            for (int i = m_PrecinctCounts.Count - 1; i >= 0; i--)
            {
                var pending = m_PrecinctCounts[i];
                int index = pending.Election.Number - 1;
                bool current = (uint)index < (uint)archive.Count && ReferenceEquals(archive[index], pending.Election);
                if (current && !wait && !pending.Results.IsCompleted) continue;
                m_PrecinctCounts.RemoveAt(i);
                if (!current) continue;
                var precincts = pending.Results.GetAwaiter().GetResult();
                if (precincts == null) continue;
                pending.Election.RecordPrecincts(precincts);
                DataVersion++;
                Mod.Log.Info($"Election #{pending.Election.Number}: {precincts.Length} precincts prepared");
            }
        }
    }
}
