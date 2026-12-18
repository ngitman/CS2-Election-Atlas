using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ElectionAtlas.Model;
using Xunit;

namespace ElectionAtlas.Model.Tests
{
    /// <summary>A save from a newer build: kept, and written back the same except for the district table's entity numbers.</summary>
    public class NewerSaveDataTests
    {
        // The game's encoding: bool one byte, int four bytes little-endian, long two ints, entity its index in the save
        // (-1 for none). Entities here: the save's index i is the loaded district id 1000 + i.
        private sealed class Reader : INewerSaveReader
        {
            private readonly BinaryReader m_In;
            public Reader(byte[] block) { m_In = new BinaryReader(new MemoryStream(block)); }
            public bool ReadBool() => m_In.ReadByte() != 0;
            public int ReadInt() => m_In.ReadInt32();
            public long ReadLong() { uint lo = (uint)m_In.ReadInt32(); return ((long)m_In.ReadInt32() << 32) | lo; }
            public long ReadDistrict() { int index = m_In.ReadInt32(); return index < 0 ? 0 : 1000 + index; }
            public byte[] ReadRest() => m_In.ReadBytes((int)(m_In.BaseStream.Length - m_In.BaseStream.Position));
        }

        // Writes entities as the index of the district in the new save, given by the order districts appear in it.
        private sealed class Writer : INewerSaveWriter
        {
            private readonly BinaryWriter m_Out;
            private readonly Dictionary<long, int> m_NewIndex;
            public Writer(Stream stream, Dictionary<long, int> newIndex) { m_Out = new BinaryWriter(stream); m_NewIndex = newIndex; }
            public void WriteBool(bool value) => m_Out.Write((byte)(value ? 1 : 0));
            public void WriteInt(int value) => m_Out.Write(value);
            public void WriteLong(long value) { m_Out.Write(unchecked((int)(value & 0xFFFFFFFF))); m_Out.Write(unchecked((int)(value >> 32))); }
            public void WriteDistrict(long id) => m_Out.Write(m_NewIndex.TryGetValue(id, out int index) ? index : -1);
            public void WriteBytes(byte[] bytes) => m_Out.Write(bytes);
        }

        private static byte[] Block(int version, bool included, (int Index, long SavedId)[] table, byte[] rest)
        {
            var stream = new MemoryStream();
            var w = new Writer(stream, new Dictionary<long, int>());
            w.WriteInt(version);
            w.WriteBool(included);
            if (included)
            {
                w.WriteInt(table.Length);
                foreach (var (index, savedId) in table)
                {
                    w.WriteInt(index);
                    w.WriteLong(savedId);
                }
                w.WriteBytes(rest);
            }
            return stream.ToArray();
        }

        private static NewerSaveData ReadBlock(byte[] block)
        {
            var reader = new Reader(block);
            int version = reader.ReadInt();
            return NewerSaveData.Read(reader, version, 100000);
        }

        private static readonly byte[] Rest = Enumerable.Range(0, 300).Select(i => (byte)(i * 37)).ToArray();

        [Fact]
        public void NewerFormat_RoundTrips_WithItsRestUnchanged()
        {
            var table = new[] { (0, 0x1_0000_0005L), (2, 0x2_0000_0009L), (-1, 0x3_0000_0001L) };
            var data = ReadBlock(Block(ElectionLedger.CurrentVersion + 1, true, table, Rest));

            Assert.Equal(ElectionLedger.CurrentVersion + 1, data.Version);
            Assert.Equal(new[] { 0x1_0000_0005L, 0x2_0000_0009L, 0x3_0000_0001L }, data.SavedDistrictIds);
            Assert.Equal(new[] { 1000L, 1002L, 0L }, data.LoadedDistrictIds);
            Assert.Equal(Rest, data.Rest);

            // Saved again: the same block, with the districts at the indexes they have in the new save.
            var stream = new MemoryStream();
            data.Write(new Writer(stream, new Dictionary<long, int> { [1000] = 7, [1002] = 3 }));
            var expected = Block(ElectionLedger.CurrentVersion + 1, true, new[] { (7, 0x1_0000_0005L), (3, 0x2_0000_0009L), (-1, 0x3_0000_0001L) }, Rest);
            Assert.Equal(expected, stream.ToArray());

            // And it reads back the same again.
            var again = ReadBlock(stream.ToArray());
            Assert.Equal(data.SavedDistrictIds, again.SavedDistrictIds);
            Assert.Equal(Rest, again.Rest);
        }

        [Fact]
        public void NewerFormat_WithoutData_KeepsNothing()
        {
            Assert.Null(ReadBlock(Block(ElectionLedger.CurrentVersion + 1, false, null, null)));
        }

        [Fact]
        public void NewerFormat_WithEmptyRest_RoundTrips()
        {
            var data = ReadBlock(Block(ElectionLedger.CurrentVersion + 2, true, new (int, long)[0], new byte[0]));
            var stream = new MemoryStream();
            data.Write(new Writer(stream, new Dictionary<long, int>()));
            Assert.Equal(Block(ElectionLedger.CurrentVersion + 2, true, new (int, long)[0], new byte[0]), stream.ToArray());
        }

        [Fact]
        public void ImplausibleDistrictTable_Throws()
        {
            var block = Block(ElectionLedger.CurrentVersion + 1, true, new (int, long)[0], new byte[0]);
            BitConverter.GetBytes(-5).CopyTo(block, 5); // the table count, after the version and the flag
            Assert.Throws<InvalidDataException>(() => ReadBlock(block));
        }

        [Fact]
        public void CurrentFormat_IsNotNewer()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new NewerSaveData(ElectionLedger.CurrentVersion, new long[0], new long[0], new byte[0]));
        }
    }
}
