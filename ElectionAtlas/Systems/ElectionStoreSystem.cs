using System;
using System.Collections.Generic;
using Colossal.Serialization.Entities;
using ElectionAtlas.Model;
using ElectionAtlas.Model.Precincts;
using Game;
using Unity.Collections;
using Entity = Unity.Entities.Entity;

namespace ElectionAtlas.Systems
{
    /// <summary>
    /// Saves the election ledger into the city's save file (phase 5), through the same system-serialization path
    /// 40 vanilla systems use. Without the mod, the game's loader logs "Serializer not found" for this block and
    /// skips it (ObsoleteSystemSerializer), so saves stay loadable.
    ///
    /// Always registered; the "Save election data" setting decides at save time whether the data is written (a
    /// flag after the version says). Versioned: a newer format than this build knows is ignored rather than
    /// misread, and a block that fails to read starts the city fresh instead of breaking the load.
    /// Size: only the last <see cref="kDetailedPolls"/> polls keep per-district approval (all the UI shows);
    /// older polls keep their citywide numbers.
    ///
    /// District ids pack the district entity (<see cref="DistrictKey"/>), and the game renumbers entities on load.
    /// So v3 writes a district table first: each live district as an entity reference plus its id at save time.
    /// The game turns entity references into the loaded entities (Colossal.Core BinaryWriter.Write(Entity) writes
    /// the entity's index in the save, BinaryReader.Read(out Entity) looks it up in the table of entities the load
    /// just created; NameSystem saves its custom names the same way), and every id read is mapped through it.
    /// v1/v2 saves have no table; ElectionSystem matches their districts by name once the city has loaded.
    ///
    /// v4 adds the city's party lineup after the table, as the text <see cref="PartyLineupSettings"/> writes (the
    /// default lineup in the mod settings uses the same text), so both are validated by one reader. A lineup that
    /// fails to read leaves the city on the default lineup and keeps its history. v1–v3 saves have none, so the
    /// city takes the default once it loads (<see cref="ElectionLedger.Lineup"/>) and the next save writes it.
    /// v5 adds each election's precinct boundaries and returns. Older saves still have their district results.
    ///
    /// A save from a newer build (a higher version) can't be read, but it isn't thrown away: its district table is read
    /// and the rest of the block kept as bytes (<see cref="NewerSaveData"/>), and while the city holds it every save
    /// writes it back instead of this build's elections, so updating the mod later brings the history back.
    /// </summary>
    public partial class ElectionStoreSystem : GameSystemBase, IDefaultSerializable, ISerializable
    {
        private const int kDetailedPolls = 24;

        // Sanity limits: a block claiming more than these is corrupt, not a big city.
        private const int kMaxElections = 100000, kMaxParties = PartyLineupSettings.MaxParties, kMaxDistricts = 100000, kMaxPolls = 1000000;
        private const int kMaxPrecincts = 100000, kMaxPrecinctRings = 100000, kMaxRingCoordinates = 2_000_000;

        private Game.City.CityConfigurationSystem m_CityConfiguration;
        private Unity.Entities.EntityQuery m_DistrictQuery;

        /// <summary>
        /// The loaded city's election state. ElectionSystem (in the hot module) runs the calendar on it; this system
        /// saves and restores it. It lives here, in the core, so a hot reload of ElectionSystem keeps the city's data.
        /// </summary>
        public ElectionSession Session { get; } = new ElectionSession();

        protected override void OnCreate()
        {
            base.OnCreate();
            m_CityConfiguration = World.GetOrCreateSystemManaged<Game.City.CityConfigurationSystem>();
            m_DistrictQuery = EntityManager.CreateEntityQuery(new Unity.Entities.EntityQueryDesc
            {
                All = new[] { Unity.Entities.ComponentType.ReadOnly<Game.Areas.District>() },
                None = new[] { Unity.Entities.ComponentType.ReadOnly<Game.Tools.Temp>(), Unity.Entities.ComponentType.ReadOnly<Game.Common.Deleted>() },
            });
        }

        protected override void OnUpdate()
        {
        }

        /// <summary>A new city or save is loading. Runs before the save's data is read (Deserialize stages it after).</summary>
        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            Session.ResetForPreload();
        }

        // The load is followed here, in the core, so a city keeps its election history when it's saved while no hot module
        // is loaded, and a hot module that first loads after the city did still finds it.
        protected override void OnGameLoaded(Context context)
        {
            base.OnGameLoaded(context);
            if (context.purpose == Purpose.LoadGame) Session.LoadedSource = context.instigatorGuid;
        }

        protected override void OnGameLoadingComplete(Purpose purpose, GameMode mode)
        {
            base.OnGameLoadingComplete(purpose, mode);
            Session.CompleteLoad(purpose, mode);
        }

        /// <summary>The city's districts as entities (not ones being drawn or deleted).</summary>
        public NativeArray<Entity> DistrictEntities(Allocator allocator) => m_DistrictQuery.ToEntityArray(allocator);

        public void SetDefaults(Context context)
        {
            Session.StageRestore(context, null, 0, null);
        }

        public void Serialize<TWriter>(TWriter writer) where TWriter : IWriter
        {
            bool citySave = writer.context.purpose == Purpose.SaveGame;
            if (citySave && Session.InGame && Session.NewerSave != null)
            {
                WriteNewerSave(writer, Session.NewerSave);
                return;
            }

            bool include = citySave && Session.InGame && (Mod.Settings?.SaveElectionData ?? true);
            writer.Write(ElectionLedger.CurrentVersion);
            writer.Write(include);
            if (!include)
            {
                if (citySave)
                    Mod.Log.Info(Session.InGame
                        ? "Election data not saved (Options > Election Atlas > Saving is off)"
                        : "Election data not saved (no loaded city)");
                return;
            }

            // v3: the district table (see the class summary).
            using (var districts = DistrictEntities(Allocator.Temp))
            {
                writer.Write(districts.Length);
                foreach (var district in districts)
                {
                    writer.Write(district);
                    WriteLong(writer, DistrictKey.Of(district));
                }
            }

            // v4: the city's party lineup.
            var lineup = Session.CurrentParties();
            WriteString(writer, PartyLineupSettings.Write(lineup));

            var prepare = Session.PrepareForSave;
            if (prepare != null)
            {
                try { prepare(); }
                catch (Exception e) { Mod.Log.Error(e, "Election data couldn't be brought up to date for this save; saving it as it is"); }
            }
            var l = Session.Ledger;
            writer.Write((int)l.State);
            writer.Write(l.UnlockedMonth);
            writer.Write(l.NextElectionMonth);
            writer.Write(l.LastMonthSeen);
            WriteString(writer, l.GoverningPartyId);
            writer.Write(l.ShutdownMonths);

            writer.Write(l.Archive.Count);
            foreach (var s in l.Archive.All)
            {
                writer.Write(s.Number);
                writer.Write(s.Year);
                writer.Write(s.Month);
                writer.Write((int)s.Rule);
                WriteLong(writer, (long)s.Seed);
                writer.Write(s.TargetTurnout);
                writer.Write(s.GoverningPartyIndex);

                writer.Write(s.Parties.Length);
                foreach (var p in s.Parties)
                {
                    WriteString(writer, p.Id);
                    WriteString(writer, p.Name);
                    writer.Write(unchecked((int)p.Color));
                    writer.Write(p.Economic);
                    writer.Write(p.Social);
                }

                writer.Write(s.Districts.Length);
                foreach (var d in s.Districts)
                {
                    WriteLong(writer, d.DistrictId);
                    WriteString(writer, d.Name);
                    WriteLong(writer, d.Eligible);
                    writer.Write(d.WinnerIndex);
                    writer.Write(d.Margin);
                    writer.Write(unchecked((int)d.MapColor));
                    writer.Write(d.PartyVotes.Length);
                    foreach (long v in d.PartyVotes) WriteLong(writer, v);
                }

                WritePrecincts(writer, s);
            }

            writer.Write(l.Polls.Count);
            int detailedFrom = l.Polls.Count - kDetailedPolls;
            for (int pi = 0; pi < l.Polls.Count; pi++)
            {
                var r = l.Polls.Records[pi];
                writer.Write(r.MonthIndex);
                WriteString(writer, r.GoverningPartyId);
                writer.Write(r.PartyIds.Length);
                foreach (var id in r.PartyIds) WriteString(writer, id);
                writer.Write(r.Approval);
                writer.Write(r.Intention.Length);
                foreach (float f in r.Intention) writer.Write(f);
                int n = pi >= detailedFrom && r.DistrictIds != null && r.DistrictApproval != null ? r.DistrictIds.Length : -1;
                writer.Write(n);
                for (int i = 0; i < n; i++)
                {
                    WriteLong(writer, r.DistrictIds[i]);
                    writer.Write(r.DistrictApproval[i]);
                }
            }

            Mod.Log.Info($"Election data saved: {l.State}, {l.Archive.Count} election(s), {l.Polls.Count} poll(s), {lineup.Length} parties; city '{m_CityConfiguration.cityName}'");
        }

        public void Deserialize<TReader>(TReader reader) where TReader : IReader
        {
            var block = SaveBlock.Find(reader);
            try
            {
                reader.Read(out int version);
                if (version > ElectionLedger.CurrentVersion)
                {
                    Session.StageNewer(reader.context, ReadNewer(reader, block, version));
                    return;
                }

                var ledger = Read(reader, version, out var remap);
                Session.StageRestore(reader.context, ledger, version, remap);
            }
            catch (Exception e)
            {
                Mod.Log.Error(e, "Election data in this save couldn't be read; the city starts with no election history");
                Session.StageRestore(reader.context, null, 0, null);
                // Skip what's left, so the game's size check after this doesn't fail the whole load.
                block?.Skip(reader);
            }
        }

        /// <summary>A block from a newer build: its district table and the rest as bytes, or null when it can't be kept.</summary>
        private static NewerSaveData ReadNewer<TReader>(TReader reader, SaveBlock block, int version) where TReader : IReader
        {
            if (block == null)
            {
                // Without the block's end the rest can't be found; reading on would run into the next system's data.
                Mod.Log.Warn($"Election data has format version {version}; this build reads up to {ElectionLedger.CurrentVersion} and can't keep it. Starting fresh.");
                return null;
            }

            var data = NewerSaveData.Read(new NewerReader<TReader>(reader, block), version, kMaxDistricts);
            if (data == null)
                Mod.Log.Info($"Election data has format version {version} and holds no elections; starting fresh");
            else
                Mod.Log.Warn($"Election data has format version {version}; this build reads up to {ElectionLedger.CurrentVersion}. " +
                    $"Kept as is ({data.Rest.Length} bytes, {data.SavedDistrictIds.Length} districts): saves write it back unchanged until a newer Election Atlas reads it.");
            return data;
        }

        private void WriteNewerSave<TWriter>(TWriter writer, NewerSaveData data) where TWriter : IWriter
        {
            // A table entry whose district has been removed since the load is written as "no entity".
            var live = new HashSet<long>();
            using (var districts = DistrictEntities(Allocator.Temp))
                foreach (var district in districts) live.Add(DistrictKey.Of(district));
            data.Write(new NewerWriter<TWriter>(writer, live));
            Mod.Log.Info($"Election data from a newer Election Atlas (format v{data.Version}) written back unchanged; this build's elections aren't saved");
        }

        /// <summary>
        /// Where this system's block ends in the save being read. The game's reader keeps that to itself (it checks it
        /// after Deserialize and throws "Data size mismatch" when the block wasn't read to the end), but it writes the
        /// block's size just before the block, and its buffer and position are fields of Colossal's BinaryReader. Null
        /// when the reader isn't laid out that way (another game version), so nothing is skipped.
        /// </summary>
        private sealed class SaveBlock
        {
            private static readonly System.Reflection.BindingFlags kFields = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public;
            private readonly NativeReference<int> m_Position;
            public readonly int End;

            private SaveBlock(NativeReference<int> position, int end) { m_Position = position; End = end; }

            public int Position => m_Position.Value;
            public int Remaining => End - m_Position.Value;

            public static SaveBlock Find<TReader>(TReader reader) where TReader : IReader
            {
                try
                {
                    object boxed = reader;
                    var type = boxed.GetType();
                    if (!(type.GetField("m_Buffer", kFields)?.GetValue(boxed) is NativeArray<byte> buffer) ||
                        !(type.GetField("m_Position", kFields)?.GetValue(boxed) is NativeReference<int> position) ||
                        !buffer.IsCreated || !position.IsCreated)
                        return null;
                    int start = position.Value;
                    if (start < 4 || start > buffer.Length) return null;
                    int size = buffer[start - 4] | buffer[start - 3] << 8 | buffer[start - 2] << 16 | buffer[start - 1] << 24;
                    if (size < 0 || size > buffer.Length - start) return null;
                    return new SaveBlock(position, start + size);
                }
                catch (Exception e)
                {
                    Mod.Log.Warn($"The save reader's layout isn't the expected one ({e.Message}); unread election data can't be skipped");
                    return null;
                }
            }

            /// <summary>Reads what's left of the block.</summary>
            public byte[] ReadRest<TReader>(TReader reader) where TReader : IReader
            {
                int n = Remaining;
                if (n < 0) throw new System.IO.InvalidDataException("read past the end of the election data");
                if (n == 0) return Array.Empty<byte>();
                using (var bytes = new NativeArray<byte>(n, Allocator.Temp, NativeArrayOptions.UninitializedMemory))
                {
                    reader.Read(bytes);
                    return bytes.ToArray();
                }
            }

            public void Skip<TReader>(TReader reader) where TReader : IReader
            {
                if (Remaining > 0) ReadRest(reader);
            }
        }

        private readonly struct NewerReader<TReader> : INewerSaveReader where TReader : IReader
        {
            private readonly TReader m_Reader;
            private readonly SaveBlock m_Block;
            public NewerReader(TReader reader, SaveBlock block) { m_Reader = reader; m_Block = block; }
            public bool ReadBool() { m_Reader.Read(out bool v); return v; }
            public int ReadInt() { m_Reader.Read(out int v); return v; }
            public long ReadLong() => ElectionStoreSystem.ReadLong(m_Reader);
            public long ReadDistrict() { m_Reader.Read(out Entity e); return e == Entity.Null ? 0 : DistrictKey.Of(e); }
            public byte[] ReadRest() => m_Block.ReadRest(m_Reader);
        }

        private readonly struct NewerWriter<TWriter> : INewerSaveWriter where TWriter : IWriter
        {
            private readonly TWriter m_Writer;
            private readonly HashSet<long> m_Live;
            public NewerWriter(TWriter writer, HashSet<long> live) { m_Writer = writer; m_Live = live; }
            public void WriteBool(bool value) => m_Writer.Write(value);
            public void WriteInt(int value) => m_Writer.Write(value);
            public void WriteLong(long value) => ElectionStoreSystem.WriteLong(m_Writer, value);
            public void WriteDistrict(long id) => m_Writer.Write(id != 0 && m_Live.Contains(id) ? DistrictKey.ToEntity(id) : Entity.Null);
            public void WriteBytes(byte[] bytes)
            {
                if (bytes.Length == 0) return;
                using (var native = new NativeArray<byte>(bytes, Allocator.Temp))
                    m_Writer.Write(native);
            }
        }

#if DEV_TOOLS
        /// <summary>Dev builds: the save reader on its own, without staging the result for a load (the autotest's in-memory
        /// round trip, Dev/SaveRoundTrip). Null when the data wasn't included.</summary>
        public static ElectionLedger DevRead<TReader>(TReader reader) where TReader : IReader
        {
            reader.Read(out int version);
            return Read(reader, version, out _);
        }
#endif

        /// <param name="remap">v3+: the saved ids mapped to the loaded districts, already applied to the ledger.
        /// Null for older formats, whose ids are still the ones they were saved with.</param>
        private static ElectionLedger Read<TReader>(TReader reader, int version, out DistrictRemap remap) where TReader : IReader
        {
            remap = null;
            if (version < 1 || version > ElectionLedger.CurrentVersion)
                throw new System.IO.InvalidDataException($"unknown election data format version {version}");
            if (version >= 2)
            {
                reader.Read(out bool included);
                if (!included) return null;
            }
            if (version >= 3)
                remap = ReadDistrictTable(reader);

            var l = new ElectionLedger();
            if (version >= 4)
                l.Parties = ReadLineup(reader);
            reader.Read(out int state); l.State = (GovernmentState)state;
            reader.Read(out l.UnlockedMonth);
            reader.Read(out l.NextElectionMonth);
            reader.Read(out l.LastMonthSeen);
            l.GoverningPartyId = ReadString(reader);
            reader.Read(out l.ShutdownMonths);

            reader.Read(out int elections);
            Check(elections, kMaxElections, "elections");
            for (int e = 0; e < elections; e++)
            {
                reader.Read(out int number);
                reader.Read(out int year);
                reader.Read(out int month);
                reader.Read(out int rule);
                ulong seed = (ulong)ReadLong(reader);
                reader.Read(out float target);
                reader.Read(out int governing);

                reader.Read(out int partyCount);
                Check(partyCount, kMaxParties, "parties");
                var parties = new PartySnapshot[partyCount];
                for (int p = 0; p < partyCount; p++)
                {
                    string id = ReadString(reader);
                    string name = ReadString(reader);
                    reader.Read(out int color);
                    reader.Read(out float economic);
                    reader.Read(out float social);
                    parties[p] = new PartySnapshot(id, name, unchecked((uint)color), economic, social);
                }

                reader.Read(out int districtCount);
                Check(districtCount, kMaxDistricts, "districts");
                var districts = new DistrictSnapshot[districtCount];
                for (int d = 0; d < districtCount; d++)
                {
                    long districtId = ReadLong(reader);
                    if (remap != null) districtId = remap.Map(districtId);
                    string name = ReadString(reader);
                    long eligible = ReadLong(reader);
                    reader.Read(out int winner);
                    reader.Read(out float margin);
                    reader.Read(out int color);
                    reader.Read(out int voteCount);
                    Check(voteCount, kMaxParties, "vote counts");
                    var votes = new long[voteCount];
                    for (int v = 0; v < voteCount; v++) votes[v] = ReadLong(reader);
                    districts[d] = new DistrictSnapshot(districtId, name, eligible, votes, winner, margin, unchecked((uint)color));
                }

                var snapshot = new ElectionSnapshot(number, year, month, (GoverningRule)rule, seed, target, governing, parties, districts);
                if (version >= 5) ReadPrecincts(reader, snapshot);
                l.Archive.Add(snapshot);
            }

            reader.Read(out int polls);
            Check(polls, kMaxPolls, "polls");
            for (int i = 0; i < polls; i++)
            {
                reader.Read(out int monthIndex);
                string governingId = ReadString(reader);
                reader.Read(out int idCount);
                Check(idCount, kMaxParties, "poll parties");
                var ids = new string[idCount];
                for (int k = 0; k < idCount; k++) ids[k] = ReadString(reader);
                reader.Read(out float approval);
                reader.Read(out int intentionCount);
                Check(intentionCount, kMaxParties, "poll intentions");
                var intention = new float[intentionCount];
                for (int k = 0; k < intentionCount; k++) reader.Read(out intention[k]);
                reader.Read(out int n);
                long[] districtIds = null;
                float[] districtApproval = null;
                if (n >= 0)
                {
                    Check(n, kMaxDistricts, "poll districts");
                    districtIds = new long[n];
                    districtApproval = new float[n];
                    for (int k = 0; k < n; k++)
                    {
                        long districtId = ReadLong(reader);
                        districtIds[k] = remap != null ? remap.Map(districtId) : districtId;
                        reader.Read(out districtApproval[k]);
                    }
                }

                l.Polls.Add(new PollRecord(monthIndex, governingId, ids, approval, intention, districtIds, districtApproval));
            }

            string lineup = l.Parties != null ? $"{l.Parties.Length} parties" : "no party lineup";
            Mod.Log.Info($"Election data read (format v{version}): {l.State}, {l.Archive.Count} election(s), {l.Polls.Count} poll(s), {lineup}");
            return l;
        }

        /// <summary>v5: each election's precincts (district index, number, eligible, map color, party votes, outline rings).</summary>
        private static void WritePrecincts<TWriter>(TWriter writer, ElectionSnapshot election) where TWriter : IWriter
        {
            writer.Write(election.Precincts.Count);
            foreach (var precinct in election.Precincts)
            {
                writer.Write(precinct.District);
                writer.Write(precinct.Number);
                WriteLong(writer, precinct.Tally.Eligible);
                writer.Write(unchecked((int)precinct.MapColor));
                foreach (long votes in precinct.PartyVotes) WriteLong(writer, votes);
                writer.Write(precinct.Rings.Length);
                foreach (var ring in precinct.Rings)
                {
                    writer.Write(ring.Length);
                    foreach (int coordinate in ring) writer.Write(coordinate);
                }
            }
        }

        private static void ReadPrecincts<TReader>(TReader reader, ElectionSnapshot election) where TReader : IReader
        {
            reader.Read(out int count);
            Check(count, kMaxPrecincts, "precincts");
            if (count == 0) return;
            var precincts = new PrecinctSnapshot[count];
            for (int q = 0; q < count; q++)
            {
                reader.Read(out int district);
                reader.Read(out int number);
                long eligible = ReadLong(reader);
                reader.Read(out int color);
                var votes = new long[election.Parties.Length];
                for (int p = 0; p < votes.Length; p++) votes[p] = ReadLong(reader);
                reader.Read(out int ringCount);
                Check(ringCount, kMaxPrecinctRings, "precinct rings");
                var rings = new int[ringCount][];
                for (int r = 0; r < ringCount; r++)
                {
                    reader.Read(out int length);
                    Check(length, kMaxRingCoordinates, "precinct ring coordinates");
                    if (length < 6 || length % 2 != 0) throw new FormatException("Invalid precinct ring.");
                    var ring = new int[length];
                    for (int i = 0; i < length; i++) reader.Read(out ring[i]);
                    rings[r] = ring;
                }
                precincts[q] = new PrecinctSnapshot(district, number, rings, eligible, votes, unchecked((uint)color));
            }

            // Every byte of the block has been read, so a precinct that doesn't fit its election can be dropped on its
            // own: the election keeps its district results and the rest of the history still loads.
            try { election.RecordPrecincts(precincts); }
            catch (ArgumentException e)
            {
                Mod.Log.Warn($"Election #{election.Number}'s precincts in this save don't match its districts ({e.Message}); it shows districts only");
            }
        }

        /// <summary>The city's party lineup, or null (with a warning) when it doesn't read: the city then takes the default.</summary>
        private static Party[] ReadLineup<TReader>(TReader reader) where TReader : IReader
        {
            string text = ReadString(reader);
            try { return PartyLineupSettings.ReadSaved(text); }
            catch (FormatException ex)
            {
                Mod.Log.Warn($"The party lineup in this save couldn't be read ({ex.Message}); the city uses the default lineup");
                return null;
            }
        }

        /// <summary>Saved district id -> the loaded district's id. Entities that didn't load come back null and are skipped.</summary>
        private static DistrictRemap ReadDistrictTable<TReader>(TReader reader) where TReader : IReader
        {
            reader.Read(out int count);
            Check(count, kMaxDistricts, "saved districts");
            var known = new Dictionary<long, long>(count);
            for (int i = 0; i < count; i++)
            {
                reader.Read(out Entity district);
                long savedId = ReadLong(reader);
                if (district != Entity.Null && !known.ContainsKey(savedId)) known[savedId] = DistrictKey.Of(district);
            }

            return new DistrictRemap(known);
        }

        private static void Check(int count, int max, string what)
        {
            if (count < 0 || count > max)
                throw new System.IO.InvalidDataException($"implausible number of {what}: {count}");
        }

        // Strings: a presence flag then the text, so null survives a round trip.
        private static void WriteString<TWriter>(TWriter writer, string s) where TWriter : IWriter
        {
            writer.Write(s != null);
            if (s != null) writer.Write(s);
        }

        private static string ReadString<TReader>(TReader reader) where TReader : IReader
        {
            reader.Read(out bool present);
            if (!present) return null;
            reader.Read(out string s);
            return s;
        }

        private static void WriteLong<TWriter>(TWriter writer, long v) where TWriter : IWriter
        {
            writer.Write(unchecked((int)(v & 0xFFFFFFFF)));
            writer.Write(unchecked((int)(v >> 32)));
        }

        private static long ReadLong<TReader>(TReader reader) where TReader : IReader
        {
            reader.Read(out int lo);
            reader.Read(out int hi);
            return ((long)hi << 32) | (uint)lo;
        }
    }
}
