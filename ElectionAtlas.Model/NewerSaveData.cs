using System;
using System.Collections.Generic;

namespace ElectionAtlas.Model
{
    /// <summary>Reads a newer save's election block in the game's encoding. The game side wraps its save reader.</summary>
    public interface INewerSaveReader
    {
        bool ReadBool();
        int ReadInt();
        long ReadLong();
        /// <summary>A district entity reference, as the loaded district's id; 0 when it didn't load.</summary>
        long ReadDistrict();
        /// <summary>Every byte left in the block, which ends the read.</summary>
        byte[] ReadRest();
    }

    /// <summary>Writes a kept newer save's election block in the game's encoding.</summary>
    public interface INewerSaveWriter
    {
        void WriteBool(bool value);
        void WriteInt(int value);
        void WriteLong(long value);
        /// <summary>A district entity reference by its current id; 0 (or a district that's gone) writes "no entity".</summary>
        void WriteDistrict(long districtId);
        void WriteBytes(byte[] bytes);
    }

    /// <summary>
    /// Election data from a newer Election Atlas than this build reads (a format above
    /// <see cref="ElectionLedger.CurrentVersion"/>), kept so that saving the city doesn't destroy it.
    ///
    /// Every format from v3 on starts the same way: the version, the "includes data" flag, then the district table
    /// (each district as an entity reference and its id at save time). Entity references are numbered per save file,
    /// so the table is read and written again the normal way, against the districts of the city as loaded. Everything
    /// after it is kept as bytes and written back unchanged.
    ///
    /// Limit: an entity reference a newer format puts after the table can't be renumbered this way. v6 has one (the
    /// building a recorded decision was about), which may then point at nothing or at another entity.
    /// </summary>
    public sealed class NewerSaveData
    {
        public NewerSaveData(int version, long[] savedDistrictIds, long[] loadedDistrictIds, byte[] rest)
        {
            if (version <= ElectionLedger.CurrentVersion) throw new ArgumentOutOfRangeException(nameof(version));
            if (savedDistrictIds.Length != loadedDistrictIds.Length) throw new ArgumentException("District tables differ in length.");
            Version = version;
            SavedDistrictIds = savedDistrictIds;
            LoadedDistrictIds = loadedDistrictIds;
            Rest = rest ?? throw new ArgumentNullException(nameof(rest));
        }

        public int Version { get; }
        /// <summary>Each table entry's district id when the newer build saved it.</summary>
        public long[] SavedDistrictIds { get; }
        /// <summary>The same entries' districts as loaded here; 0 for one that didn't load.</summary>
        public long[] LoadedDistrictIds { get; }
        /// <summary>The rest of the block, unread.</summary>
        public byte[] Rest { get; }

        /// <summary>
        /// Reads what follows the version of a newer block. Null when the block holds no election data (its flag is
        /// off); then there's nothing to keep. Reads to the end of the block either way.
        /// </summary>
        public static NewerSaveData Read(INewerSaveReader reader, int version, int maxDistricts)
        {
            if (!reader.ReadBool())
            {
                reader.ReadRest();
                return null;
            }

            int count = reader.ReadInt();
            if (count < 0 || count > maxDistricts)
                throw new System.IO.InvalidDataException($"implausible number of saved districts: {count}");
            var saved = new long[count];
            var loaded = new long[count];
            for (int i = 0; i < count; i++)
            {
                loaded[i] = reader.ReadDistrict();
                saved[i] = reader.ReadLong();
            }

            return new NewerSaveData(version, saved, loaded, reader.ReadRest());
        }

        /// <summary>Writes the whole block back, version first, with the district table pointed at the city's districts now.</summary>
        public void Write(INewerSaveWriter writer)
        {
            writer.WriteInt(Version);
            writer.WriteBool(true);
            writer.WriteInt(SavedDistrictIds.Length);
            for (int i = 0; i < SavedDistrictIds.Length; i++)
            {
                writer.WriteDistrict(LoadedDistrictIds[i]);
                writer.WriteLong(SavedDistrictIds[i]);
            }
            writer.WriteBytes(Rest);
        }
    }
}
