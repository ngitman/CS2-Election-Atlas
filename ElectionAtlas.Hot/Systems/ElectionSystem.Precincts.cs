using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Tasks;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Precincts;
using Unity.Collections;
using Unity.Mathematics;

namespace ElectionAtlas.Systems
{
    public partial class ElectionSystem
    {
        private PrecinctInputReader m_PrecinctInput;
        private Task<PreparedPrecincts> m_CensusPrecincts;
        private uint? m_PreparedDistrictGeometry;
        private uint? m_CensusDistrictGeometry;
        // Elections whose precincts are still being counted: in the session, so a hot reload doesn't drop them.
        private List<(ElectionSnapshot Election, Task<PrecinctSnapshot[]> Results)> m_PrecinctCounts => m_Session.PrecinctCounts;

        /// <summary>How long a save waits for an election's precincts still being counted. Precincts not ready by then
        /// stay with the election in memory and go into the next save.</summary>
        private const int kSaveWaitMs = 3000;

        /// <summary>The player's "Precinct maps" option. Off: new elections record no precincts and the census skips
        /// the precinct work; precincts already recorded stay viewable.</summary>
        private static bool PrecinctsEnabled => Mod.Settings?.PrecinctMaps ?? true;

        /// <summary>
        /// A hash of the districts' outlines (entity and node positions), to tell whether a census's precinct plan still
        /// matches the districts. Content, not chunk versions: those change whenever a system writes the chunk or
        /// moves an entity, which would throw away good plans. A few dozen districts of a few dozen nodes each, and
        /// it runs only when a census starts or an election is held.
        /// </summary>
        private uint DistrictGeometryVersion()
        {
            using var districts = DistrictEntities(Allocator.Temp);
            uint version = (uint)districts.Length * 2654435761u;
            foreach (var district in districts)
            {
                uint hash = 2166136261u;
                hash = (hash ^ (uint)district.Index) * 16777619u;
                hash = (hash ^ (uint)district.Version) * 16777619u;
                if (EntityManager.HasBuffer<Game.Areas.Node>(district))
                {
                    var nodes = EntityManager.GetBuffer<Game.Areas.Node>(district, true);
                    for (int i = 0; i < nodes.Length; i++)
                    {
                        hash = (hash ^ math.asuint(nodes[i].m_Position.x)) * 16777619u;
                        hash = (hash ^ math.asuint(nodes[i].m_Position.z)) * 16777619u;
                    }
                }
                version += hash; // order-independent: the query's entity order isn't stable
            }
            return version;
        }

        // Take precinct inputs only for the census an election will use: the one ahead of a scheduled election, or the
        // read a due election is waiting for. Other monthly censuses (polls) skip the work.
        private bool RecordPrecinctHomes(int month) => PrecinctsEnabled && !m_DistrictQuery.IsEmptyIgnoreFilter &&
            (m_Session.PendingElection || ElectionSchedule.IsDue(month + 1, Ledger.NextElectionMonth));

        private Task<PreparedPrecincts> PreparePrecincts(GroupTable table, DistrictInfo[] districts)
        {
            var homes = m_Reader.TakeHomes();
            if (homes == null || !PrecinctsEnabled || table.TotalVoters == 0 || districts.Length <= 1) return null;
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

        /// <summary>
        /// Attaches finished precinct counts to their elections, only for the current city's archive. With
        /// <paramref name="waitMs"/>, waits up to that long in all for counts still running (a save); any not ready by
        /// then stay queued for a later call. Never throws: a bad count costs that election its precincts, nothing more.
        /// </summary>
        internal void CollectPrecinctCounts(int waitMs = 0)
        {
            if (m_PrecinctCounts.Count == 0) return;
            var archive = Ledger.Archive;
            var waited = Stopwatch.StartNew();
            for (int i = m_PrecinctCounts.Count - 1; i >= 0; i--)
            {
                var pending = m_PrecinctCounts[i];
                int index = pending.Election.Number - 1;
                bool current = (uint)index < (uint)archive.Count && ReferenceEquals(archive[index], pending.Election);
                if (current && !pending.Results.IsCompleted)
                {
                    int left = waitMs - (int)waited.ElapsedMilliseconds;
                    if (left <= 0 || !((IAsyncResult)pending.Results).AsyncWaitHandle.WaitOne(left))
                    {
                        if (waitMs > 0)
                            Mod.Log.Warn($"Election #{pending.Election.Number}'s precincts weren't ready for this save; the next save includes them");
                        continue;
                    }
                }
                m_PrecinctCounts.RemoveAt(i);
                if (!current) continue;
                try
                {
                    var precincts = pending.Results.GetAwaiter().GetResult();
                    if (precincts == null) continue;
                    pending.Election.RecordPrecincts(precincts);
                    DataVersion++;
                    Mod.DevLog($"Election #{pending.Election.Number}: {precincts.Length} precincts recorded");
                }
                catch (Exception e)
                {
                    Mod.Log.Error(e, $"Precinct results for election #{pending.Election.Number} were dropped; its district results are unchanged");
                }
            }
        }
    }
}
