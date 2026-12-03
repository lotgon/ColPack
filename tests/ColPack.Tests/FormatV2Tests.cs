using System.Buffers.Binary;
using ColPack.Batches;
using Xunit;
using static ColPack.Tests.TableBatchKit;

namespace ColPack.Tests
{
    /// <summary>
    /// Batch format 2: a section per column, string columns, nulls in any column, more rows and columns than format 1,
    /// and the columns not asked for left compressed.
    /// </summary>
    public class FormatV2Tests
    {
        private const byte V2 = TableBatchCodec.FormatVersion2;

        private static TableBatch RoundTripV2(TableBatch batch, TableBatchEncodeStats stats = null)
        {
            var bytes = TableBatchCodec.Encode(batch, V2, stats);
            Assert.Equal(V2, TableBatchCodec.ReadHeader(bytes).FormatVersion);
            var decoded = TableBatchCodec.Decode(bytes);
            AssertSame(batch, decoded);
            return decoded;
        }

        private static string[] Strings(ulong seed, int rows)
        {
            var g = new SeededRows(seed);
            string[] symbols = ["EURCHF", "EURUSD", "GBPUSD", "", "ÄÖÜ ü", "a,b", "say \"hi\"", "line\nbreak", "\U0001F600"];
            var values = new string[rows];
            for (int r = 0; r < rows; r++)
                values[r] = g.Below(4) switch
                {
                    0 => symbols[g.Below(symbols.Length)],
                    1 => "order-" + g.Below(100_000),
                    2 => $"{g.Below(1000)}.{g.Below(100):D2} lots",
                    _ => symbols[0],
                };
            return values;
        }


        [Fact]
        public void Quotes_with_nulls_round_trip_in_a_batch_larger_than_format_1_allows()
        {
            var stats = new TableBatchEncodeStats();
            RoundTripV2(Quotes(5, 100_000, nullPercent: 3), stats);
            Assert.Equal(1, stats.Batches);
            Assert.True(stats.NullCells > 0);
        }

        [Fact]
        public void The_extreme_values_round_trip()
        {
            long[] longs = [long.MinValue, long.MaxValue, 0, -1, 1, long.MinValue + 1, long.MaxValue - 1, int.MinValue, int.MaxValue];
            double[] doubles = [double.NaN, BitConverter.Int64BitsToDouble(0x7FF8_0000_DEAD_BEEF), 0.0, -0.0, double.PositiveInfinity,
                double.NegativeInfinity, double.Epsilon, double.MaxValue, double.MinValue, 0.1, 123456.789];
            int rows = longs.Length * doubles.Length;
            var time = new long[rows];
            var ints = new long[rows];
            var reals = new double[rows];
            for (int i = 0; i < rows; i++)
            {
                time[i] = longs[i % longs.Length];
                ints[i] = longs[(i / 3) % longs.Length];
                reals[i] = doubles[i % doubles.Length];
            }

            RoundTripV2(Batch(TableBatchColumn.Time(time), TableBatchColumn.Int64(ints), TableBatchColumn.Double(reals)));
        }

        [Fact]
        public void String_columns_round_trip_with_nulls_empty_strings_and_any_text()
        {
            int rows = 5_000;
            var nulls = Map(rows, r => r % 7 == 3);
            var text = Strings(11, rows);
            for (int r = 0; r < rows; r++)
                if (nulls is not null && TableNullMap.IsNull(nulls, r))
                    text[r] = null;

            var constant = Enumerable.Repeat("EURCHF", rows).ToArray();
            var stats = new TableBatchEncodeStats();
            RoundTripV2(Batch(TableBatchColumn.Time(Enumerable.Range(0, rows).Select(i => Start + i).ToArray()),
                TableBatchColumn.String(text, nulls), TableBatchColumn.String(constant)), stats);
            Assert.Equal(2, stats.StringCoded);
        }

        [Fact]
        public void A_string_column_of_nulls_only_round_trips()
        {
            int rows = 100;
            var nulls = Map(rows, _ => true);
            RoundTripV2(Batch(TableBatchColumn.Time(new long[rows]), TableBatchColumn.String(new string[rows], nulls)));
        }

        [Theory]
        [InlineData("time with nulls")]
        [InlineData("string")]
        [InlineData("double")]
        public void A_first_column_that_is_not_a_key_gives_a_header_without_a_key_range(string shape)
        {
            int rows = 300;
            var first = shape switch
            {
                "time with nulls" => TableBatchColumn.Time(Enumerable.Range(0, rows).Select(i => i % 5 == 0 ? 0 : Start + i).ToArray(), Map(rows, r => r % 5 == 0)),
                "string" => TableBatchColumn.String(Strings(3, rows)),
                _ => TableBatchColumn.Double(Enumerable.Range(0, rows).Select(i => i * 0.25).ToArray()),
            };

            var batch = Batch(first, TableBatchColumn.Int64(Enumerable.Range(0, rows).Select(i => (long)i).ToArray()));
            var bytes = TableBatchCodec.Encode(batch, V2);
            var header = TableBatchCodec.ReadHeader(bytes);

            Assert.False(header.HasKeyRange);
            Assert.Equal(0, header.FirstTime);
            Assert.Equal(0, header.LastTime);
            AssertSame(batch, TableBatchCodec.Decode(bytes));
        }

        [Fact]
        public void A_time_first_column_without_nulls_gives_its_first_and_last_time()
        {
            var batch = Quotes(8, 3_000);
            var header = TableBatchCodec.ReadHeader(TableBatchCodec.Encode(batch, V2));

            Assert.True(header.HasKeyRange);
            Assert.Equal(batch.Time.Min(), header.FirstTime);
            Assert.Equal(batch.Time.Max(), header.LastTime);
        }

        [Fact]
        public void Only_the_columns_asked_for_are_decoded()
        {
            var batch = Quotes(9, 2_000, nullPercent: 4);
            var bytes = TableBatchCodec.Encode(batch, V2);

            foreach (var wanted in new[] { new[] { false, true, false, true }, new[] { true, false, false, false }, new[] { false, false, false, false } })
            {
                var decoded = TableBatchCodec.Decode(bytes, wanted);
                Assert.Equal(batch.Columns.Count, decoded.Columns.Count);
                Assert.Equal(batch.RowCount, decoded.RowCount);
                for (int c = 0; c < wanted.Length; c++)
                {
                    if (!wanted[c])
                    {
                        Assert.Null(decoded.Columns[c]);
                        continue;
                    }

                    AssertSame(Batch(batch.Columns[c]), Batch(decoded.Columns[c]));
                }
            }

            Assert.Throws<ArgumentException>(() => TableBatchCodec.Decode(bytes, new bool[3]));
        }

        [Fact]
        public void Format_1_batches_honour_a_selection_too()
        {
            var batch = Quotes(10, 500);
            var decoded = TableBatchCodec.Decode(TableBatchCodec.Encode(batch), [false, true, false, false]);
            Assert.Null(decoded.Columns[0]);
            Assert.Equal(500, decoded.RowCount);
            AssertSame(Batch(batch.Columns[1]), Batch(decoded.Columns[1]));
        }

        [Fact]
        public void Multiples_of_a_common_divisor_are_scaled_and_round_trip()
        {
            int rows = 20_000;
            var g = new SeededRows(12);
            var lots = Enumerable.Range(0, rows).Select(_ => 100_000 * (1 + g.Below(90)) * (g.Chance(50) ? 1 : -1)).ToArray();
            var stats = new TableBatchEncodeStats();
            RoundTripV2(Batch(TableBatchColumn.Time(Enumerable.Range(0, rows).Select(i => Start + i * 7L).ToArray()), TableBatchColumn.Int64(lots)), stats);
            Assert.True(stats.ScaledColumns >= 1);
        }

        [Theory]
        [InlineData(new[] { long.MinValue, 0L, 2L })]
        [InlineData(new[] { long.MinValue, long.MinValue })]
        [InlineData(new[] { 0L, 0L, 0L })]
        [InlineData(new[] { long.MaxValue - 1, 2L, -4L })]
        [InlineData(new[] { 6L })]
        [InlineData(new[] { -9_223_372_036_854_775_800L, 9_223_372_036_854_775_800L, 0L })]
        public void Divisor_edge_cases_round_trip(long[] values)
        {
            RoundTripV2(Batch(TableBatchColumn.Time(values.Select((_, i) => (long)i).ToArray()), TableBatchColumn.Int64(values)));
            RoundTripV2(Batch(TableBatchColumn.Int64(values)));
        }

        [Fact]
        public void More_than_255_columns_round_trip()
        {
            int columns = 300, rows = 20;
            var list = new List<TableBatchColumn> { TableBatchColumn.Time(Enumerable.Range(0, rows).Select(i => Start + i).ToArray()) };
            for (int c = 1; c < columns; c++)
                list.Add(c % 3 == 0
                    ? TableBatchColumn.Double(Enumerable.Range(0, rows).Select(i => c + i * 0.5).ToArray())
                    : c % 3 == 1
                        ? TableBatchColumn.Int64(Enumerable.Range(0, rows).Select(i => (long)c * i).ToArray())
                        : TableBatchColumn.String(Enumerable.Range(0, rows).Select(i => $"c{c}r{i}").ToArray()));

            var decoded = RoundTripV2(new TableBatch(Schema, list));
            Assert.Equal(columns, decoded.Columns.Count);
        }

        [Fact]
        public void The_encoder_refuses_more_rows_than_format_2_allows_and_strings_in_format_1()
        {
            int rows = TableBatchCodec.MaxRowsV2 + 1;
            Assert.Throws<ArgumentException>(() => TableBatchCodec.Encode(Batch(TableBatchColumn.Int64(new long[rows])), V2));
            Assert.Throws<ArgumentException>(() => TableBatchCodec.Encode(Batch(TableBatchColumn.Time([1]), TableBatchColumn.String(["x"]))));
        }

        [Fact]
        public void Every_single_byte_change_behind_a_valid_checksum_is_refused_or_decodes_whole()
        {
            int rows = 400;
            var nulls = Map(rows, r => r % 9 == 0);
            var text = Strings(13, rows);
            foreach (var r in Enumerable.Range(0, rows).Where(r => r % 9 == 0))
                text[r] = null;
            var quotes = Quotes(14, rows, nullPercent: 5);
            var source = TableBatchCodec.Encode(new TableBatch(Schema, quotes.Columns.Append(TableBatchColumn.String(text, nulls)).ToArray()), V2);
            var g = new SeededRows(15);

            for (int position = 0; position < source.Length; position++)
            {
                if (position is >= 44 and < 48)
                    continue;

                var damaged = (byte[])source.Clone();
                damaged[position] ^= (byte)(1 + g.Below(255));
                BinaryPrimitives.WriteUInt32LittleEndian(damaged.AsSpan(44), TableBatchCodec.Checksum(damaged));

                try
                {
                    var batch = TableBatchCodec.Decode(damaged);
                    var header = TableBatchCodec.ReadHeader(damaged);
                    Assert.Equal(header.RowCount, batch.RowCount);
                    Assert.Equal(header.ColumnCount, batch.Columns.Count);
                }
                catch (TableBatchFormatException)
                {
                }
            }
        }

        [Fact]
        public void A_batch_cut_at_any_length_or_with_a_changed_byte_is_refused()
        {
            var source = TableBatchCodec.Encode(Quotes(16, 300, nullPercent: 2), V2);

            for (int length = 0; length < source.Length; length++)
                Assert.Throws<TableBatchFormatException>(() => TableBatchCodec.Decode(source.AsSpan(0, length)));

            for (int position = 0; position < source.Length; position++)
            {
                var damaged = (byte[])source.Clone();
                damaged[position] ^= 0x41;
                Assert.Throws<TableBatchFormatException>(() => TableBatchCodec.Decode(damaged));
            }
        }
    }
}
