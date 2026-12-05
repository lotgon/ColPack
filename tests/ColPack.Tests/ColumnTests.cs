using System.Text;
using ColPack.Format;
using Xunit;

namespace ColPack.Tests
{
    /// <summary>The shared coders on their own: CRC-32C, the integer and double columns, the varint reader, the raw bits.</summary>
    public class ColumnTests
    {
        /// <summary>Doubles whose bits a codec must keep: signed zeros, NaN payloads, infinities, subnormals, extremes.</summary>
        private static readonly double[] SpecialDoubles =
        [
            0.0, -0.0, double.NaN, BitConverter.Int64BitsToDouble(0x7FF8_0000_0000_1234), BitConverter.Int64BitsToDouble(unchecked((long)0xFFF0_0000_0000_0001)),
            double.PositiveInfinity, double.NegativeInfinity, double.Epsilon, -double.Epsilon, double.MaxValue, double.MinValue,
            1.0 / 3.0, 0.1, 123.45, -9007199254740993.0, 1e300, 5e-324,
        ];


        [Fact]
        public void Crc32C_matches_the_standard_check_value()
        {
            var crc = ~Crc32C.Update(uint.MaxValue, Encoding.ASCII.GetBytes("123456789"));
            Assert.Equal(0xE3069283u, crc);
        }

        /// <summary>
        /// The hardware path (.NET 8) and the slicing-by-8 table agree with a bit-at-a-time reference on every length
        /// around the 8-byte stride, and chained calls equal one call over the whole span.
        /// </summary>
        [Fact]
        public void Crc32C_software_and_hardware_paths_agree_with_a_bitwise_reference()
        {
            var random = new Random(32);
            var data = new byte[1000];
            random.NextBytes(data);

            foreach (int length in Enumerable.Range(0, 40).Concat([63, 64, 65, 255, 256, 257, 999, 1000]))
            {
                var span = data.AsSpan(0, length);
                uint expected = Bitwise(uint.MaxValue, span);

                Assert.Equal(expected, Crc32C.Update(uint.MaxValue, span));
                Assert.Equal(expected, Crc32C.UpdateSoftware(uint.MaxValue, span));

                int split = length / 3;
                Assert.Equal(expected, Crc32C.Update(Crc32C.Update(uint.MaxValue, span.Slice(0, split)), span.Slice(split)));
            }

            static uint Bitwise(uint crc, ReadOnlySpan<byte> bytes)
            {
                foreach (var b in bytes)
                {
                    crc ^= b;
                    for (int k = 0; k < 8; k++)
                        crc = (crc & 1) != 0 ? (crc >> 1) ^ Crc32C.Polynomial : crc >> 1;
                }

                return crc;
            }
        }

        [Fact]
        public void Integer_columns_round_trip_extremes_in_every_mode()
        {
            var random = new Random(5);
            long[][] columns =
            [
                [long.MinValue],
                [long.MaxValue, long.MinValue, long.MaxValue, 0, -1, 1],
                Enumerable.Range(0, 100).Select(i => (long)i * 1_000_000_000).ToArray(),        // constant step: second difference
                Enumerable.Range(0, 100).Select(i => (long)(i % 3)).ToArray(),                  // small values: bit-level raw
                Enumerable.Range(0, 100).Select(_ => random.NextInt64(long.MinValue, long.MaxValue)).ToArray(),
                Enumerable.Repeat(42L, 7).ToArray(),
                Enumerable.Range(0, 100).Select(_ => random.NextInt64(16, 64)).ToArray(),          // one varint byte each
            ];

            var modes = new HashSet<byte>();

            foreach (var column in columns)
            {
                var sink = new ByteSink();
                IntColumn.Write(sink, column);
                modes.Add(sink.Written[0]);

                var decoded = new long[column.Length];
                var reader = new ByteReader(sink.Written);
                IntColumn.Read(ref reader, decoded);

                Assert.Equal(column, decoded);
                Assert.Equal(0, reader.Remaining);
            }

            Assert.Equal(new byte[] { IntColumn.ModeConstant, IntColumn.ModeVarint, IntColumn.ModeBits }, modes.OrderBy(m => m));
        }

        [Fact]
        public void Double_columns_round_trip_every_bit_pattern_in_every_mode()
        {
            var random = new Random(6);
            double[][] columns =
            [
                SpecialDoubles,
                Enumerable.Range(0, 200).Select(i => Math.Round(100 + i * 0.25, 2)).ToArray(),         // decimal
                Enumerable.Range(0, 200).Select(_ => random.NextDouble()).ToArray(),                    // XOR / Gorilla
                Enumerable.Range(0, 200).Select(i => i % 10 == 0 ? random.NextDouble() : 1.5).ToArray(), // Gorilla wins on repeats
                Enumerable.Repeat(-0.0, 3).ToArray(),
                Enumerable.Range(0, 50).Select(_ => BitConverter.Int64BitsToDouble(random.NextInt64())).ToArray(),
            ];

            var modes = new HashSet<byte>();

            foreach (var column in columns)
            {
                var bits = column.Select(d => (ulong)BitConverter.DoubleToInt64Bits(d)).ToArray();
                var sink = new ByteSink();
                DoubleColumn.Write(sink, bits);
                modes.Add(sink.Written[0]);

                var decoded = new ulong[bits.Length];
                var reader = new ByteReader(sink.Written);
                DoubleColumn.Read(ref reader, decoded);

                Assert.Equal(bits, decoded);
                Assert.Equal(0, reader.Remaining);
            }

            Assert.Equal(new byte[] { DoubleColumn.ModeConstant, DoubleColumn.ModeXorBytes, DoubleColumn.ModeDecimal, DoubleColumn.ModeGorilla },
                modes.OrderBy(m => m));
        }

        [Fact]
        public void Decimal_scaling_rejects_values_it_cannot_rebuild()
        {
            var mantissas = new long[1];

            Assert.False(DoubleColumn.TryFindDecimalExponent([(ulong)BitConverter.DoubleToInt64Bits(-0.0)], mantissas, out _));
            Assert.False(DoubleColumn.TryFindDecimalExponent([(ulong)BitConverter.DoubleToInt64Bits(double.NaN)], mantissas, out _));
            Assert.False(DoubleColumn.TryFindDecimalExponent([(ulong)BitConverter.DoubleToInt64Bits(1e20)], mantissas, out _));
            Assert.True(DoubleColumn.TryFindDecimalExponent([(ulong)BitConverter.DoubleToInt64Bits(0.29)], mantissas, out var e));
            Assert.Equal(2, e);
            Assert.Equal(29, mantissas[0]);
        }

        [Fact]
        public void Varint_reader_rejects_overlong_and_overflowing_input()
        {
            byte[] overflow = [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x02];
            byte[] tooLong = [0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x00];
            byte[] max = [0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01];

            Assert.Throws<ChunkFormatException>(() => { var r = new ByteReader(overflow); r.ReadVarUInt(); });
            Assert.Throws<ChunkFormatException>(() => { var r = new ByteReader(tooLong); r.ReadVarUInt(); });
            Assert.Equal(ulong.MaxValue, new ByteReader(max).ReadVarUInt());
        }

        /// <summary>
        /// A DateTime rebuilt from ticks and kind bits holds exactly those 64 bits, the ambiguous-local kind 3
        /// included; pairs out of range are corrupt.
        /// </summary>
        [Fact]
        public void RawBits_rebuild_the_raw_DateTime_bits_including_kind()
        {
            const long ticks = 638_000_000_000_000_000;
            DateTimeKind[] kinds = [DateTimeKind.Unspecified, DateTimeKind.Utc, DateTimeKind.Local, DateTimeKind.Local];

            foreach (var kind in Enumerable.Range(0, 4))
            {
                var dt = RawBits.ToDateTime(ticks, kind);

                Assert.Equal(ticks, dt.Ticks);
                Assert.Equal(kinds[kind], dt.Kind);
                Assert.Equal(kind, RawBits.KindBits(dt));
            }

            Assert.Equal(DateTime.MaxValue, RawBits.ToDateTime(DateTime.MaxValue.Ticks, 0));
            Assert.Equal(ChunkFormatError.Corrupt, Assert.Throws<ChunkFormatException>(() => RawBits.ToDateTime(DateTime.MaxValue.Ticks + 1, 0)).Error);
            Assert.Equal(ChunkFormatError.Corrupt, Assert.Throws<ChunkFormatException>(() => RawBits.ToDateTime(-1, 0)).Error);
            Assert.Equal(ChunkFormatError.Corrupt, Assert.Throws<ChunkFormatException>(() => RawBits.ToDateTime(0, 4)).Error);
        }
    }
}
