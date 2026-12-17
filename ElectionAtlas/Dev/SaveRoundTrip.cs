#if DEV_TOOLS
using System;
using System.Collections.Generic;
using System.Linq;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Approval;
using ElectionAtlas.Systems;
using Unity.Collections;
using BinaryReader = Colossal.Serialization.Entities.BinaryReader;
using BinaryWriter = Colossal.Serialization.Entities.BinaryWriter;
using Context = Colossal.Serialization.Entities.Context;
using Entity = Unity.Entities.Entity;
using Purpose = Colossal.Serialization.Entities.Purpose;

namespace ElectionAtlas.Dev
{
    /// <summary>
    /// Dev builds only. Saves the election data into memory with the game's own binary writer and reads it back with its
    /// binary reader, through ElectionStoreSystem's real Serialize and read code, as a save and a load would. District and
    /// building entities go through entity tables the way a save file maps them (BinaryWriter writes table[entity.Index].Index,
    /// BinaryReader looks the number up in its table). Nothing touches the disk or the loaded save.
    /// </summary>
    internal static class SaveRoundTrip
    {
        public sealed class Result
        {
            /// <summary>The ledger as a load would read it; null when "Save election data" is off (nothing is written).</summary>
            public ElectionLedger Ledger;
            public int Bytes;
            public int BytesRead;
            /// <summary>The ids of the districts that exist now; any other id comes back as a dissolved district's.</summary>
            public HashSet<long> CurrentIds;
            /// <summary>The buildings in the government's record that still exist; any other comes back as none.</summary>
            public HashSet<long> CurrentBuildings;
        }

        public static Result Run(ElectionStoreSystem store, ElectionSystem elections)
        {
            using (var districts = elections.DistrictEntities(Allocator.Temp))
            {
                // Every entity the election data mentions and that exists, as the game's own save would list them.
                var entities = new List<Entity>();
                foreach (var e in districts) entities.Add(e);
                var currentBuildings = new HashSet<long>();
                foreach (var action in elections.Ledger.Approval.Actions.Actions)
                    if (action.IsLocal && elections.EntityManager.Exists(DistrictKey.ToEntity(action.Building)) && currentBuildings.Add(action.Building))
                        entities.Add(DistrictKey.ToEntity(action.Building));

                int maxIndex = 0;
                foreach (var e in entities) maxIndex = Math.Max(maxIndex, e.Index);
                // Save side: live entity index -> its number in the save. Load side: number -> the (same) live entity.
                var saveTable = new NativeArray<Entity>(maxIndex + 1, Allocator.Temp);
                var loadTable = new NativeArray<Entity>(entities.Count + 1, Allocator.Temp); // 0 is "no entity"
                for (int i = 0; i < entities.Count; i++)
                {
                    saveTable[entities[i].Index] = new Entity { Index = i + 1, Version = entities[i].Version };
                    loadTable[i + 1] = entities[i];
                }

                var currentIds = new HashSet<long>();
                foreach (var e in districts) currentIds.Add(DistrictKey.Of(e));

                var buffer = new NativeList<byte>(4096, Allocator.Temp);
                var position = new NativeReference<int>(0, Allocator.Temp);
                try
                {
                    var writer = new BinaryWriter();
                    writer.Initialize(new Context(Purpose.SaveGame, Game.Version.current, Colossal.Hash128.Empty), buffer, saveTable);
                    store.Serialize(writer);

                    var reader = new BinaryReader();
                    reader.Initialize(new Context(Purpose.LoadGame, Game.Version.current, Colossal.Hash128.Empty), buffer.AsArray(), position, loadTable);
                    var ledger = ElectionStoreSystem.DevRead(reader);
                    return new Result { Ledger = ledger, Bytes = buffer.Length, BytesRead = position.Value, CurrentIds = currentIds, CurrentBuildings = currentBuildings };
                }
                finally
                {
                    buffer.Dispose();
                    position.Dispose();
                    saveTable.Dispose();
                    loadTable.Dispose();
                }
            }
        }

        /// <summary>
        /// What a load would get differently from <paramref name="live"/> (empty when nothing). Polls compare their citywide
        /// numbers only, since the save keeps district approval for the latest polls alone. A district that no longer exists
        /// comes back with a dissolved id, numbered in the order the reader meets it, so those only need to map one to one.
        /// </summary>
        public static List<string> Differences(ElectionLedger live, Party[] liveLineup, Result saved)
        {
            var loaded = saved.Ledger;
            var diffs = new List<string>();
            var dissolved = new Dictionary<long, long>();
            var dissolvedBack = new Dictionary<long, long>();
            bool SameDistrict(long liveId, long loadedId)
            {
                if (liveId == DistrictInfo.OutsideId || saved.CurrentIds.Contains(liveId)) return liveId == loadedId;
                if (loadedId >= 0) return false;
                if (dissolved.TryGetValue(liveId, out long seen)) return seen == loadedId;
                if (dissolvedBack.ContainsKey(loadedId)) return false;
                dissolved[liveId] = loadedId;
                dissolvedBack[loadedId] = liveId;
                return true;
            }
            void Expect(bool same, string what)
            {
                if (!same && diffs.Count < 5) diffs.Add(what);
            }

            Expect(loaded.Parties != null && PartyLineupSettings.Write(loaded.Parties) == PartyLineupSettings.Write(liveLineup), "party lineup");
            Expect(loaded.State == live.State, $"government state {loaded.State} (live {live.State})");
            Expect(loaded.UnlockedMonth == live.UnlockedMonth, "unlocked month");
            Expect(loaded.NextElectionMonth == live.NextElectionMonth, "next election month");
            Expect(loaded.LastMonthSeen == live.LastMonthSeen, "last month seen");
            Expect(loaded.GoverningPartyId == live.GoverningPartyId, "governing party");
            Expect(loaded.ShutdownMonths == live.ShutdownMonths, "shutdown months");

            Expect(loaded.Archive.Count == live.Archive.Count, $"{loaded.Archive.Count} elections (live {live.Archive.Count})");
            for (int i = 0; i < Math.Min(loaded.Archive.Count, live.Archive.Count); i++)
            {
                var a = live.Archive[i];
                var b = loaded.Archive[i];
                string e = $"election #{a.Number}";
                Expect(a.Number == b.Number && a.Year == b.Year && a.Month == b.Month && a.Rule == b.Rule && a.Seed == b.Seed &&
                    a.TargetTurnout == b.TargetTurnout && a.GoverningPartyIndex == b.GoverningPartyIndex, $"{e} header");
                Expect(a.Parties.Length == b.Parties.Length, $"{e} party count");
                for (int p = 0; p < Math.Min(a.Parties.Length, b.Parties.Length); p++)
                    Expect(a.Parties[p].Id == b.Parties[p].Id && a.Parties[p].Name == b.Parties[p].Name && a.Parties[p].Color == b.Parties[p].Color &&
                        a.Parties[p].Economic == b.Parties[p].Economic && a.Parties[p].Social == b.Parties[p].Social, $"{e} party {p + 1}");
                Expect(a.Districts.Length == b.Districts.Length, $"{e} district count");
                for (int d = 0; d < Math.Min(a.Districts.Length, b.Districts.Length); d++)
                {
                    var x = a.Districts[d];
                    var y = b.Districts[d];
                    bool same = SameDistrict(x.DistrictId, y.DistrictId) && x.Name == y.Name && x.Eligible == y.Eligible && x.WinnerIndex == y.WinnerIndex &&
                        x.Margin == y.Margin && x.MapColor == y.MapColor && x.PartyVotes.Length == y.PartyVotes.Length;
                    for (int v = 0; same && v < x.PartyVotes.Length; v++) same = x.PartyVotes[v] == y.PartyVotes[v];
                    Expect(same, $"{e} district '{x.Name}'");
                }
                Expect(a.Precincts.Count == b.Precincts.Count, $"{e} precinct count");
                for (int q = 0; q < Math.Min(a.Precincts.Count, b.Precincts.Count); q++)
                {
                    var x = a.Precincts[q];
                    var y = b.Precincts[q];
                    Expect(x.District == y.District && x.Number == y.Number && x.Tally.Eligible == y.Tally.Eligible &&
                        x.MapColor == y.MapColor && x.PartyVotes.SequenceEqual(y.PartyVotes) && x.Rings.Length == y.Rings.Length &&
                        x.Rings.Zip(y.Rings, (left, right) => left.SequenceEqual(right)).All(same => same), $"{e} precinct {q + 1}");
                }
            }

            Expect(loaded.Polls.Count == live.Polls.Count, $"{loaded.Polls.Count} polls (live {live.Polls.Count})");
            for (int i = 0; i < Math.Min(loaded.Polls.Count, live.Polls.Count); i++)
            {
                var a = live.Polls.Records[i];
                var b = loaded.Polls.Records[i];
                bool same = a.MonthIndex == b.MonthIndex && a.GoverningPartyId == b.GoverningPartyId && a.Approval == b.Approval &&
                    a.Intention.Length == b.Intention.Length && a.PartyIds.Length == b.PartyIds.Length;
                for (int k = 0; same && k < a.Intention.Length; k++) same = a.Intention[k] == b.Intention[k];
                for (int k = 0; same && k < a.PartyIds.Length; k++) same = a.PartyIds[k] == b.PartyIds[k];
                for (int t = 0; same && t < TermBreakdown.Count; t++) same = a.Terms[t] == b.Terms[t];
                Expect(same, $"poll {ElectionSchedule.Format(a.MonthIndex)}");
            }

            var decisions = live.Approval.Actions.Actions;
            var decisionsBack = loaded.Approval.Actions.Actions;
            Expect(decisions.Count == decisionsBack.Count, $"{decisionsBack.Count} government decisions (live {decisions.Count})");
            for (int i = 0; i < Math.Min(decisions.Count, decisionsBack.Count); i++)
            {
                var a = decisions[i];
                var b = decisionsBack[i];
                Expect(a.Kind == b.Kind && a.Key == b.Key && a.Delta == b.Delta && a.Time == b.Time && a.X == b.X && a.Z == b.Z && a.Range == b.Range &&
                    b.Building == (saved.CurrentBuildings.Contains(a.Building) ? a.Building : 0), $"government decision {i + 1} ({ElectionSystem.Describe(a)})");
            }
            var levers = live.Approval.Levers.Settled;
            var leversBack = loaded.Approval.Levers.Settled;
            Expect(levers == null ? leversBack == null : leversBack != null && levers.SequenceEqual(leversBack), "budgets, taxes and fees");
            var grid = live.Approval.References;
            var gridBack = loaded.Approval.References;
            Expect(grid == null ? gridBack == null : gridBack != null && grid.Width == gridBack.Width && grid.Height == gridBack.Height &&
                grid.Time == gridBack.Time && grid.Values.SequenceEqual(gridBack.Values), "what people are used to per map cell");
            return diffs;
        }
    }
}
#endif
