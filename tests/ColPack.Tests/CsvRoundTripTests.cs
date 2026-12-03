using System.Text;
using ColPack.Batches;
using ColPack.Csv;
using Xunit;

namespace ColPack.Tests
{
    /// <summary>A CSV packed and unpacked comes back byte for byte, whatever its dialect and cells.</summary>
    public class CsvRoundTripTests
    {
        internal static byte[] Pack(byte[] csv, CsvPackOptions options = null)
        {
            using var output = new MemoryStream();
            CsvPacker.Pack(() => new MemoryStream(csv), output, options ?? new CsvPackOptions { RowsPerBatch = 3 });
            return output.ToArray();
        }

        internal static byte[] Unpack(byte[] colpack)
        {
            using var reader = ColPackReader.Open(new MemoryStream(colpack));
            using var output = new MemoryStream();
            CsvUnpacker.Unpack(reader, output);
            return output.ToArray();
        }

        private static ColPackSchema RoundTrip(string text, CsvPackOptions options = null, bool bom = false)
        {
            var csv = Encoding.UTF8.GetBytes(text);
            if (bom)
                csv = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(csv).ToArray();

            var packed = Pack(csv, options);
            Assert.Equal(Encoding.UTF8.GetString(csv), Encoding.UTF8.GetString(Unpack(packed)));
            using var reader = ColPackReader.Open(new MemoryStream(packed));
            return reader.Schema;
        }

        private const string Ticks =
            "date_time;bid_price;bid_volume;ask_price;ask_volume\n" +
            "2022-01-03 00:00:00.123;1.035;1000000;1.03596;500000\n" +
            "2022-01-03 00:00:00.123;1.0352;1000000;1.036;500000\n" +
            "2022-01-03 00:00:01.000;1.0351;2000000;1.03601;0\n" +
            "2022-01-03 00:00:02.999;1.035;1000000;1.03596;500000\n";


        [Fact]
        public void Ticks_round_trip_with_their_types_inferred()
        {
            var schema = RoundTrip(Ticks);
            Assert.Equal(["date_time", "bid_price", "bid_volume", "ask_price", "ask_volume"], schema.Columns.Select(c => c.Name));
            Assert.Equal([TableColumnType.Time, TableColumnType.Double, TableColumnType.Int64, TableColumnType.Double, TableColumnType.Int64],
                schema.Columns.Select(c => c.Type));
            Assert.Equal("ms", schema.Columns[0].Unit);
            Assert.Equal("yyyy-MM-dd HH:mm:ss.fff", schema.Columns[0].TextFormat);
            Assert.Equal(";", schema.Metadata[CsvPacker.KeyDelimiter]);
        }

        [Theory]
        [InlineData("crlf")]
        [InlineData("no final newline")]
        [InlineData("crlf without a final newline")]
        public void Line_breaks_and_the_last_line_are_kept(string shape)
        {
            string text = shape.StartsWith("crlf") ? Ticks.Replace("\n", "\r\n") : Ticks;
            if (shape.EndsWith("final newline"))
                text = text.Substring(0, text.Length - (shape.StartsWith("crlf") ? 2 : 1));
            RoundTrip(text);
        }

        [Fact]
        public void A_byte_order_mark_is_kept() => RoundTrip(Ticks, bom: true);

        [Fact]
        public void A_file_without_a_header_round_trips() =>
            RoundTrip(Ticks.Substring(Ticks.IndexOf('\n') + 1), new CsvPackOptions { HasHeader = false, RowsPerBatch = 2 });

        [Theory]
        [InlineData("x\n1.50\n1.5\n")]                  // fixed and plain decimals in one column
        [InlineData("x\n007\n7\n")]                     // a leading zero
        [InlineData("x\n-0\n+5\n0\n")]                  // signs an integer does not write
        [InlineData("x\n1e10\n1.0E-5\nNaN\n")]          // exponents
        [InlineData("x\n0.1000000000000000055511151231257827\n0.1\n")] // more digits than a double holds
        [InlineData("x\n9223372036854775807\n-9223372036854775808\n9223372036854775808\n")] // beyond int64
        [InlineData("x\n1.\n.5\n-.5\n")]
        [InlineData("x\n 1\n1 \n")]                    // spaces
        public void Cells_that_are_not_canonical_numbers_round_trip(string text) => RoundTrip(text);

        [Fact]
        public void Quoted_cells_round_trip_however_they_were_quoted() =>
            RoundTrip("a,b,c\n" +
                      "\"x,y\",\"say \"\"hi\"\"\",plain\n" +
                      "\"line\nbreak\",\"\",\n" +
                      "\"quoted without need\",,\"\"\n" +
                      "Ünïcødé 😀,\"\"\"\",x\n");

        [Fact]
        public void Empty_cells_are_nulls_in_every_column_the_first_included()
        {
            var schema = RoundTrip("t,i,d,s\n" +
                                   "2022-01-03 00:00:00,1,1.5,a\n" +
                                   ",,,\n" +
                                   "2022-01-03 00:00:02,,2.5,\n" +
                                   "2022-01-03 00:00:03,3,,b\n");
            Assert.Equal([TableColumnType.Time, TableColumnType.Int64, TableColumnType.Double, TableColumnType.String], schema.Columns.Select(c => c.Type));
        }

        [Theory]
        [InlineData("t\n2022-01-03\n2022-12-31\n", "yyyy-MM-dd", "s")]
        [InlineData("t\n2022-01-03 10:11:12.1234567\n1970-01-01 00:00:00.0000000\n", "yyyy-MM-dd HH:mm:ss.fffffff", "100ns")]
        [InlineData("t\n2022-01-03 10:11:12.123456789\n", "yyyy-MM-dd HH:mm:ss.fffffffff", "ns")]
        public void Time_patterns_are_inferred_with_their_unit(string text, string pattern, string unit)
        {
            var schema = RoundTrip(text);
            Assert.Equal(TableColumnType.Time, schema.Columns[0].Type);
            Assert.Equal(pattern, schema.Columns[0].TextFormat);
            Assert.Equal(unit, schema.Columns[0].Unit);
        }

        [Theory]
        [InlineData("t\n2022-02-30 00:00:00\n")] // not a date
        [InlineData("t\n2022-01-03T00:00:00Z\n")]
        [InlineData("t\n2022-01-03 00:00:00\n2022-01-03 00:00\n")]
        public void Cells_that_are_not_one_time_pattern_round_trip_as_text(string text) => RoundTrip(text);

        [Fact]
        public void A_single_cell_and_a_header_without_rows_round_trip()
        {
            RoundTrip("x\n1\n");
            RoundTrip("1");
        }

        [Fact]
        public void Many_batches_round_trip()
        {
            var sb = new StringBuilder("t;v;s\n");
            var g = new SeededRows(3);
            long t = 1_600_000_000_000;
            for (int i = 0; i < 5_000; i++)
            {
                t += g.Below(3_000);
                sb.Append(new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(t).ToString("yyyy-MM-dd HH:mm:ss.fff")).Append(';')
                  .Append(g.Chance(3) ? "" : (1 + g.Below(100_000) / 100_000.0).ToString("R", System.Globalization.CultureInfo.InvariantCulture)).Append(';')
                  .Append(g.Chance(50) ? "buy" : "sell").Append('\n');
            }

            RoundTrip(sb.ToString(), new CsvPackOptions { RowsPerBatch = 777 });
        }
    }
}
