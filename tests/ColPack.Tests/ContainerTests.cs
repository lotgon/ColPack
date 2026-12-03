using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using ColPack.Batches;
using ColPack.Csv;
using Xunit;
using static ColPack.Tests.TableBatchKit;

namespace ColPack.Tests
{
    /// <summary>The .colpack container: written front to back, read from the footer, refused whole when damaged.</summary>
    public class ContainerTests
    {
        private static readonly ColPackSchema QuoteSchema = new(
        [
            new ColumnSpec("time", TableColumnType.Time, "100ns"),
            new ColumnSpec("bid", TableColumnType.Double),
            new ColumnSpec("ask", TableColumnType.Double),
            new ColumnSpec("size", TableColumnType.Int64),
        ], new Dictionary<string, string> { ["symbol"] = "EURCHF", ["ü"] = "ä" });

        private static (byte[] File, List<TableBatch> Batches) Written(int batches, int rows)
        {
            var list = Enumerable.Range(0, batches).Select(b => Quotes((ulong)b + 1, rows, nullPercent: 2)).ToList();
            // Consecutive key ranges: shift each batch after the previous one.
            for (int b = 1; b < list.Count; b++)
            {
                long shift = list[b - 1].Time.Max() - list[b].Time.Min() + 1;
                for (int r = 0; r < rows; r++)
                    list[b].Time[r] += shift;
            }

            using var stream = new MemoryStream();
            using (var writer = new ColPackWriter(stream, QuoteSchema, leaveOpen: true))
            {
                foreach (var batch in list)
                    writer.WriteBatch(batch);
                writer.TrailerMetadata["note"] = "done";
                writer.Complete();
            }
            return (stream.ToArray(), list);
        }

        private static ColPackFormatError Refusal(byte[] file) =>
            Assert.Throws<ColPackFormatException>(() =>
            {
                using var reader = ColPackReader.Open(new MemoryStream(file));
                for (int i = 0; i < reader.Batches.Count; i++)
                    reader.ReadBatch(i);
            }).Error;


        [Fact]
        public void Batches_schema_and_metadata_come_back()
        {
            var (file, batches) = Written(5, 1_000);
            using var reader = ColPackReader.Open(new MemoryStream(file));

            Assert.Equal(QuoteSchema.Columns.Select(c => c.ToString()), reader.Schema.Columns.Select(c => c.ToString()));
            Assert.Equal("EURCHF", reader.Schema.Metadata["symbol"]);
            Assert.Equal("ä", reader.Schema.Metadata["ü"]);
            Assert.Equal("done", reader.TrailerMetadata["note"]);
            Assert.Equal(5_000, reader.RowCount);
            Assert.Equal(5, reader.Batches.Count);

            for (int i = 0; i < batches.Count; i++)
            {
                var decoded = reader.ReadBatch(i);
                AssertSame(batches[i], decoded);
                Assert.Equal(batches[i].Time.Min(), reader.Batches[i].FirstKey);
                Assert.Equal(batches[i].Time.Max(), reader.Batches[i].LastKey);
            }
        }

        [Fact]
        public void A_key_range_finds_exactly_the_batches_that_meet_it()
        {
            var (file, batches) = Written(6, 200);
            using var reader = ColPackReader.Open(new MemoryStream(file));

            long from = batches[2].Time.Max(), to = batches[4].Time.Min();
            Assert.Equal([2, 3, 4], reader.BatchesBetween(from, to));
            Assert.Equal([0], reader.BatchesBetween(long.MinValue, batches[0].Time.Min()));
            Assert.Empty(reader.BatchesBetween(batches[5].Time.Max() + 1, long.MaxValue));
        }

        [Fact]
        public void A_file_without_batches_is_valid()
        {
            using var stream = new MemoryStream();
            using (var writer = new ColPackWriter(stream, QuoteSchema, leaveOpen: true))
                writer.Complete();

            using var reader = ColPackReader.Open(new MemoryStream(stream.ToArray()));
            Assert.Equal(0, reader.RowCount);
            Assert.Empty(reader.Batches);
        }

        [Fact]
        public void A_file_cut_anywhere_is_refused()
        {
            var (file, _) = Written(2, 100);
            for (int length = 0; length < file.Length; length += length < 64 ? 1 : 37)
                Refusal(file.AsSpan(0, length).ToArray());
        }

        [Fact]
        public void A_changed_byte_anywhere_is_refused()
        {
            var (file, _) = Written(2, 100);
            for (int position = 0; position < file.Length; position++)
            {
                var damaged = (byte[])file.Clone();
                damaged[position] ^= 0x10;
                Refusal(damaged);
            }
        }

        [Fact]
        public void Something_else_is_not_a_colpack_file()
        {
            Assert.Equal(ColPackFormatError.NotAColPackFile, Refusal(Encoding.ASCII.GetBytes("date_time;bid\n2022-01-03;1.5\n")));
        }

        [Fact]
        public void An_index_that_disagrees_with_its_batch_is_refused()
        {
            var (file, _) = Written(2, 100);
            using var reader = ColPackReader.Open(new MemoryStream(file));
            var bytes0 = reader.ReadBatchBytes(0);

            // The bytes of batch 0 given as batch 1: a valid batch that is not the one the index describes.
            var error = Assert.Throws<ColPackFormatException>(() => reader.Decode(1, bytes0)).Error;
            Assert.Equal(ColPackFormatError.CorruptBatch, error);
        }

        [Fact]
        public void Writing_after_complete_or_a_batch_of_another_shape_is_refused()
        {
            using var stream = new MemoryStream();
            using var writer = new ColPackWriter(stream, QuoteSchema, leaveOpen: true);
            Assert.ThrowsAny<ArgumentException>(() => writer.WriteBatch(Batch(TableBatchColumn.Time([1]), TableBatchColumn.Double([1.0]))));
            writer.Complete();
            Assert.ThrowsAny<InvalidOperationException>(() => writer.WriteBatch(Quotes(1, 10)));
        }
    }


    public class TextTests
    {
        [Theory]
        [InlineData("yyyy-MM-dd HH:mm:ss.fff", "ms")]
        [InlineData("yyyy-MM-dd HH:mm:ss", "s")]
        [InlineData("yyyy-MM-dd HH:mm:ss.ffffff", "us")]
        [InlineData("yyyy-MM-dd HH:mm:ss.fffffff", "100ns")]
        [InlineData("yyyy-MM-dd HH:mm:ss.fffffffff", "ns")]
        [InlineData("dd.MM.yyyy HH:mm", "s")]
        public void Times_format_and_parse_back_over_the_whole_range(string pattern, string unit)
        {
            var format = TimeFormat.Parse(pattern);
            Assert.Equal(unit, format.Unit);
            var g = new SeededRows(1);
            var buffer = new byte[64];
            long min = TimeFormat.FromDateTime(new DateTime(1, 1, 1, 0, 0, 0, DateTimeKind.Utc), unit);
            long max = TimeFormat.FromDateTime(new DateTime(9999, 12, 31, 23, 59, 59, DateTimeKind.Utc), unit);

            for (int i = 0; i < 20_000; i++)
            {
                long value = min + (long)(g.Next() % (ulong)(max - min));
                if (!pattern.Contains("ss"))
                    value -= value % (60 * format.UnitsPerSecond);

                Assert.True(format.TryFormat(value, buffer, out int n));
                Assert.True(format.TryParse(buffer.AsSpan(0, n), out long back), Encoding.ASCII.GetString(buffer, 0, n));
                Assert.Equal(value, back);

                // A following time, mostly within the same second (the formatter keeps the text of the last second).
                long next = value + g.Below(3) * format.UnitsPerSecond / 1000 * (pattern.Contains("ss") ? 1 : 60_000);
                var nextText = new byte[64];
                Assert.True(format.TryFormat(next, nextText, out int m));
                Assert.True(format.TryParse(nextText.AsSpan(0, m), out long nextBack), Encoding.ASCII.GetString(nextText, 0, m));
                Assert.Equal(next, nextBack);

                if (unit is "s" or "ms" && pattern.StartsWith("yyyy"))
                {
                    var expected = TimeFormat.ToDateTime(value, unit).ToString(pattern, CultureInfo.InvariantCulture);
                    Assert.Equal(expected, Encoding.ASCII.GetString(buffer, 0, n));
                }
            }
        }

        [Theory]
        [InlineData("2022-01-03 10:11:12.123", "yyyy-MM-dd HH:mm:ss.fff")]
        [InlineData("2022-01-03", "yyyy-MM-dd")]
        [InlineData("2022-01-03T10:11:12", "yyyy-MM-ddTHH:mm:ss")]
        [InlineData("1.5", null)]
        [InlineData("20220103", null)]
        public void A_time_pattern_is_detected_from_the_shape_of_one_cell(string text, string pattern) =>
            Assert.Equal(pattern, TimeFormat.Detect(Encoding.ASCII.GetBytes(text)));

        [Theory]
        [InlineData("2022-13-03")]
        [InlineData("2022-02-29")]
        [InlineData("2022-01-32")]
        public void A_cell_of_the_shape_but_not_a_date_does_not_parse(string text) =>
            Assert.False(TimeFormat.Parse(TimeFormat.Detect(Encoding.ASCII.GetBytes(text))).TryParse(Encoding.ASCII.GetBytes(text), out _));

        [Fact]
        public void Plain_text_of_a_double_is_its_shortest_round_trip_text_without_an_exponent()
        {
            var g = new SeededRows(2);
            var buffer = new byte[NumberText.MaxLength];

            for (int i = 0; i < 200_000; i++)
            {
                double value = (i % 4) switch
                {
                    0 => Math.Round((long)g.Below(10_000_000) / 100_000.0, 5),
                    1 => BitConverter.Int64BitsToDouble((long)g.Next()),
                    2 => g.Below(1_000_000_000) * Math.Pow(10, g.Below(30) - 15),
                    _ => (double)(long)g.Next(),
                };
                if (double.IsNaN(value) || double.IsInfinity(value))
                    continue;

                if (!NumberText.TryFormatPlain(value, buffer, out int n))
                {
#if NET
                    Assert.Fail($"{value:R} has no plain text");
#endif
                    continue; // .NET Framework: no text of 17 digits or fewer parses back as the value
                }
                var span = buffer.AsSpan(0, n);

                // The same text whatever fraction digits are tried first.
                int hint = (int)g.Below(17) - 1;
                var hinted = new byte[NumberText.MaxLength];
                Assert.True(NumberText.TryFormatPlain(value, hinted, out int m, ref hint));
                Assert.Equal(Encoding.ASCII.GetString(buffer, 0, n), Encoding.ASCII.GetString(hinted, 0, m));
                Assert.True(NumberText.TryParseDouble(span, out double back, out _), Encoding.ASCII.GetString(buffer, 0, n));
#if NET
                // On .NET Framework the slow path of the parse (beyond 15 digits) is the runtime's, not correctly rounded;
                // the packer's check of every row turns such a column into text there, so nothing is lost.
                Assert.Equal(BitConverter.DoubleToInt64Bits(value), BitConverter.DoubleToInt64Bits(back));
#endif

                var text = Encoding.ASCII.GetString(buffer, 0, n);
                Assert.DoesNotContain("E", text);
#if NET
                // .NET Framework's double.Parse is not always correctly rounded beyond 15 digits.
                Assert.Equal(value, double.Parse(text, CultureInfo.InvariantCulture));
                // .NET Framework's "R" is not always the shortest text.
                var r = value.ToString("R", CultureInfo.InvariantCulture);
                if (!r.Contains("E"))
                    Assert.Equal(r, text);
#endif
            }
        }

        [Theory]
        [InlineData("0", 0L)]
        [InlineData("-1", -1L)]
        [InlineData("9223372036854775807", long.MaxValue)]
        [InlineData("-9223372036854775808", long.MinValue)]
        public void Canonical_integers_parse(string text, long value)
        {
            Assert.True(NumberText.TryParseInt64(Encoding.ASCII.GetBytes(text), out long parsed));
            Assert.Equal(value, parsed);
            var buffer = new byte[24];
            Assert.Equal(text, Encoding.ASCII.GetString(buffer, 0, NumberText.FormatInt64(value, buffer)));
        }

        [Theory]
        [InlineData("007")]
        [InlineData("-0")]
        [InlineData("+5")]
        [InlineData("9223372036854775808")]
        [InlineData("")]
        [InlineData("1.0")]
        public void Integers_that_would_not_come_back_the_same_are_refused(string text) =>
            Assert.False(NumberText.TryParseInt64(Encoding.ASCII.GetBytes(text), out _));
    }
}
