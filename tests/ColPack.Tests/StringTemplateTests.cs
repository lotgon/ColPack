using ColPack.Format;
using Xunit;
using Xunit.Abstractions;

namespace ColPack.Tests
{
    /// <summary>String column mode 2 (templates with numeric slots): restoration, tokenizing, limits, choice, corruption.</summary>
    public class StringTemplateTests(ITestOutputHelper output)
    {
        /// <summary>The row count the limit tests divide the slot value limit by (4,096 rows of 64 slots each).</summary>
        private const int ColumnRows = 4096;


        // ------------------------------------------------------------------ restoration rules, one row each

        [Theory]
        [InlineData(0L, 0, 0, "0")]
        [InlineData(5L, 0, 0, "5")]
        [InlineData(-5L, 0, 0, "-5")]                         // M < 0 writes '-'
        [InlineData(123L, 0, 3, "000123")]                    // Z zeros before the digits
        [InlineData(0L, 0, 2, "000")]
        [InlineData(long.MaxValue, 0, 0, "9223372036854775807")]
        [InlineData(-long.MaxValue, 0, 0, "-9223372036854775807")]
        [InlineData(50L, 2, 0, "0.50")]                       // F > 0: padded to F + 1 digits, '.' before the last F
        [InlineData(-50L, 2, 0, "-0.50")]
        [InlineData(5L, 3, 0, "0.005")]
        [InlineData(0L, 2, 0, "0.00")]
        [InlineData(0L, 1, 0, "0.0")]
        [InlineData(1205L, 2, 0, "12.05")]
        [InlineData(10L, 1, 0, "1.0")]
        [InlineData(5L, 1, 1, "00.5")]                        // Z zeros before the padded integer part
        [InlineData(1L, 1, 2, "000.1")]
        [InlineData(-1L, 1, 2, "-000.1")]                     // never written by the encoder; restored as written
        [InlineData(123456789012345678L, 18, 0, "0.123456789012345678")]
        [InlineData(1L, 24, 0, "0.000000000000000000000001")]  // F above 18 significant digits
        public void A_slot_restores_by_the_rules(long m, int f, int z, string expected)
        {
            var buffer = new char[256];
            int written = StringTemplate.FormatSlot(buffer, m, f, z);

            Assert.Equal(expected, new string(buffer, 0, written));
            Assert.Equal(expected.Length, StringTemplate.SlotLength(m, f, z));
        }

        [Theory]
        [InlineData("", "", "")]
        [InlineData("plain text", "plain text", "")]
        [InlineData("5", "|", "5,0,0")]
        [InlineData("a 12 b", "a | b", "12,0,0")]
        [InlineData("-5", "|", "-5,0,0")]                         // sign folded
        [InlineData("-0", "-|", "0,0,0")]                         // zero has no sign: '-' stays literal
        [InlineData("-0.0", "-|", "0,1,0")]
        [InlineData("-000.1", "-|", "1,1,2")]                     // leading zeros: '-' stays literal
        [InlineData("-0.50", "|", "-50,2,0")]
        [InlineData("007", "|", "7,0,2")]
        [InlineData("000", "|", "0,0,2")]
        [InlineData("00.5", "|", "5,1,1")]
        [InlineData("1.", "|.", "1,0,0")]                         // digits on one side of '.': integer + literal
        [InlineData(".5", ".|", "5,0,0")]
        [InlineData("1..2", "|..|", "1,0,0;2,0,0")]
        [InlineData("1.2.3", "|.|", "12,1,0;3,0,0")]
        [InlineData("10.0.0.1", "|.|", "100,1,0;1,1,0")]
        [InlineData("--3", "-|", "-3,0,0")]
        [InlineData("+5", "+|", "5,0,0")]                         // only '-' folds
        [InlineData("5-3", "||", "5,0,0;-3,0,0")]
        [InlineData("a-b", "a-b", "")]
        [InlineData("1e-5", "|e|", "1,0,0;-5,0,0")]
        [InlineData("1,5", "|,|", "1,0,0;5,0,0")]
        [InlineData("9223372036854775807", "|", "9223372036854775807,0,0")]
        [InlineData("9223372036854775808", "9223372036854775808", "")] // beyond int64: literal
        [InlineData("-9223372036854775808", "-9223372036854775808", "")]
        [InlineData("12345678901234567890", "12345678901234567890", "")]
        [InlineData("123456789012345678.5", "|.|", "123456789012345678,0,0;5,0,0")] // 19 significant digits: two slots
        [InlineData("12345678901234567.8", "|", "123456789012345678,1,0")]         // 18 significant digits: one slot
        [InlineData("0.123456789012345678", "|", "123456789012345678,18,0")]
        [InlineData("١٢٣ １２ ²", "١٢٣ １２ ²", "")] // only ASCII digits form runs
        [InlineData("x٢ 5", "x٢ |", "5,0,0")]
        [InlineData("\U0001F600 1.5 東", "\U0001F600 | 東", "15,1,0")]
        public void A_string_tokenizes_by_the_rules(string input, string template, string slots)
        {
            var (segments, actual) = StringTemplate.Tokenize(input);

            Assert.Equal(template, string.Join("|", segments));
            Assert.Equal(slots, string.Join(";", actual.Select(s => $"{s.M},{s.F},{s.Z}")));
            Assert.Equal(input, StringTemplate.Restore(segments, actual));
        }

        [Fact]
        public void The_caps_leave_runs_literal()
        {
            int cap = StringTemplate.MaxLeadingZeros, fcap = StringTemplate.MaxFractionDigits;

            AssertSlots(new string('0', cap) + "1", (1, 0, cap));                         // Z at its cap
            AssertSlots(new string('0', cap + 1) + "1");                                  // Z above: literal
            AssertSlots("0." + new string('0', fcap - 1) + "1", (1, fcap, 0));            // F at its cap
            AssertSlots("1." + new string('0', fcap) + "1", (1, 0, 0), (1, 0, fcap));     // F above: two slots, the second with Z = 64
            AssertSlots("1." + new string('0', fcap + 1) + "1", (1, 0, 0));               // and the fraction run stays literal when Z is above too

            var many = string.Join(",", Enumerable.Range(0, StringTemplate.MaxSlotsPerTemplate + 3));
            var (segments, slots) = StringTemplate.Tokenize(many);
            Assert.Equal(StringTemplate.MaxSlotsPerTemplate, slots.Length);
            Assert.EndsWith("255,256,257", segments[^1]);
            Assert.Equal(many, StringTemplate.Restore(segments, slots));

            var atLimit = new string('a', StringTemplate.MaxStringChars - 1) + "7";
            Assert.Single(StringTemplate.Tokenize(atLimit).Slots);
            Assert.Empty(StringTemplate.Tokenize(atLimit + "a").Slots);                    // longer than the cap: one literal segment

            static void AssertSlots(string input, params (long M, int F, int Z)[] expected)
            {
                var (segments, slots) = StringTemplate.Tokenize(input);
                Assert.Equal(expected.Select(e => new StringTemplate.Slot(e.M, e.F, e.Z)), slots);
                Assert.Equal(input, StringTemplate.Restore(segments, slots));
            }
        }

        [Fact]
        public void Tokenize_then_restore_is_the_identity_on_every_shape()
        {
            int seed = Seed(18022);
            var random = new Random(seed);

            for (int i = 0; i < 50_000; i++)
            {
                var s = StringShapes.Random(random);
                var (segments, slots) = StringTemplate.Tokenize(s);
                Assert.True(s == StringTemplate.Restore(segments, slots), $"seed {seed}, string #{i}");
                Assert.True(slots.Length <= StringTemplate.MaxSlotsPerTemplate);
                Assert.All(slots, slot =>
                {
                    Assert.NotEqual(long.MinValue, slot.M);
                    Assert.InRange(slot.F, 0, StringTemplate.MaxFractionDigits);
                    Assert.InRange(slot.Z, 0, StringTemplate.MaxLeadingZeros);
                    Assert.False(slot.M < 0 && slot.Z > 0);
                });
            }
        }

        // ------------------------------------------------------------------ the column

        [Fact]
        public void Columns_round_trip_through_the_column_reader_in_every_mode()
        {
            int seed = Seed(18024);
            var random = new Random(seed);
            var modes = new HashSet<byte>();

            for (int run = 0; run < 3000; run++)
            {
                var column = StringShapes.Column(random, random.Next(1, 300));
                var sink = new ByteSink();
                StringColumn.Write(sink, column);
                modes.Add(sink.Written[0]);

                var back = new string[column.Length];
                var reader = new ByteReader(sink.Written);
                StringColumn.Read(ref reader, back);

                Assert.Equal(0, reader.Remaining);
                for (int i = 0; i < column.Length; i++)
                    Assert.True(string.Equals(column[i], back[i], StringComparison.Ordinal) && (column[i] is null) == (back[i] is null), $"seed {seed}, run {run}, row {i}");
            }

            Assert.Equal(new byte[] { 0, 1, 2 }, modes.Order());
        }

        [Fact]
        public void Rows_of_a_zero_slot_template_share_one_string_instance()
        {
            string[] column = ["ok", "value 1", "ok", "value 2", "ok"];
            var sink = new ByteSink();
            Assert.True(StringTemplate.TryWrite(sink, column));

            var back = new string[column.Length];
            var reader = new ByteReader(sink.Written);
            StringColumn.Read(ref reader, back);

            Assert.Equal(column, back);
            Assert.Same(back[0], back[2]);
            Assert.Same(back[0], back[4]);
        }

        // ------------------------------------------------------------------ the limits, exactly at and one past them

        [Fact]
        public void The_encoder_qualifies_exactly_up_to_the_slot_value_limit()
        {
            const int rows = ColumnRows, perRow = StringTemplate.MaxSlotValues / rows; // 64
            Assert.Equal(StringTemplate.MaxSlotValues, rows * perRow);

            string Row(int i, int slots) => string.Join(" ", Enumerable.Range(i, slots));

            var at = Enumerable.Range(0, rows).Select(i => Row(i, perRow)).ToArray();
            var above = at.Select((s, i) => i == 0 ? Row(i, perRow + 1) : s).ToArray();

            Assert.True(StringTemplate.TryWrite(new ByteSink(), at));
            Assert.False(StringTemplate.TryWrite(new ByteSink(), above));
            Assert.Equal(StringColumn.ModeDictionary, StringColumn.ChooseMode(above));
            AssertColumnRoundTrips(at);
            AssertColumnRoundTrips(above);
        }

        [Fact]
        public void The_encoder_qualifies_exactly_up_to_the_column_character_limit()
        {
            const int rows = 1024, length = StringTemplate.MaxColumnChars / rows; // 4,096 characters each
            Assert.Equal(StringTemplate.MaxColumnChars, rows * length);

            var at = Enumerable.Range(0, rows).Select(i => new string('a', length - 4) + (1000 + i)).ToArray();
            var above = at.Select((s, i) => i == 0 ? s + "b" : s).ToArray();

            Assert.Equal(StringTemplate.MaxColumnChars, at.Sum(s => (long)s.Length));
            Assert.True(StringTemplate.TryWrite(new ByteSink(), at));
            Assert.False(StringTemplate.TryWrite(new ByteSink(), above));
            Assert.Equal(StringColumn.ModeDictionary, StringColumn.ChooseMode(above));
            AssertColumnRoundTrips(at);
            AssertColumnRoundTrips(above);
        }

        [Fact]
        public void The_decoder_accepts_exactly_up_to_the_slot_value_limit()
        {
            const int rows = ColumnRows, perRow = StringTemplate.MaxSlotValues / rows;

            // one template of 64 slots used by every row: 262,144 slot values
            var at = Bytes(s =>
            {
                s.WriteVarUInt(1);
                Template(s, Enumerable.Repeat(" ", perRow + 1).ToArray());
                Ints(s, new long[rows]);
                for (int c = 0; c < perRow * 3; c++)
                    Ints(s, Enumerable.Repeat(c % 3 == 0 ? 7L : 0L, rows).ToArray());
            });

            // 4,095 rows of that template and one of a 65-slot template: 262,145
            var above = Bytes(s =>
            {
                s.WriteVarUInt(2);
                Template(s, Enumerable.Repeat(" ", perRow + 1).ToArray());
                Template(s, Enumerable.Repeat(" ", perRow + 2).ToArray());
                Ints(s, Enumerable.Range(0, rows).Select(i => i == rows - 1 ? 1L : 0L).ToArray());
                for (int c = 0; c < perRow * 3; c++)
                    Ints(s, Enumerable.Repeat(c % 3 == 0 ? 7L : 0L, rows - 1).ToArray());
                for (int c = 0; c < (perRow + 1) * 3; c++)
                    Ints(s, c % 3 == 0 ? 7L : 0L);
            });

            var back = new string[rows];
            var reader = new ByteReader(at);
            StringColumn.Read(ref reader, back);
            Assert.Equal(0, reader.Remaining);
            Assert.All(back, v => Assert.Equal(" " + string.Join(" ", Enumerable.Repeat("7", perRow)) + " ", v));

            AssertCorruptWithin(above, rows, 2 * 1024 * 1024, "slot values");
        }

        [Fact]
        public void The_decoder_accepts_exactly_up_to_the_column_character_limit()
        {
            const int rows = 1024, length = StringTemplate.MaxColumnChars / rows;

            byte[] Column(long lastMantissa) => Bytes(s =>
            {
                s.WriteVarUInt(1);
                Template(s, new string('a', length - 1), "");
                Ints(s, new long[rows]);
                Ints(s, Enumerable.Range(0, rows).Select(i => i == rows - 1 ? lastMantissa : 1L).ToArray());
                Ints(s, new long[rows]);
                Ints(s, new long[rows]);
            });

            var back = new string[rows];
            var reader = new ByteReader(Column(1));                 // every row 4,096 characters: 4,194,304 in all
            StringColumn.Read(ref reader, back);
            Assert.Equal(0, reader.Remaining);
            Assert.Equal(StringTemplate.MaxColumnChars, back.Sum(v => (long)v.Length));

            AssertCorruptWithin(Column(10), rows, 2 * 1024 * 1024, "characters"); // the last row one longer: 4,194,305
        }

        private static void AssertColumnRoundTrips(string[] column)
        {
            var sink = new ByteSink();
            StringColumn.Write(sink, column);
            var back = new string[column.Length];
            var reader = new ByteReader(sink.Written);
            StringColumn.Read(ref reader, back);
            Assert.Equal(0, reader.Remaining);
            Assert.Equal(column, back);
        }


        // ------------------------------------------------------------------ the encoder's choice (encoder revision 1)

        public static IEnumerable<object[]> ChoiceCases()
        {
            yield return ["constant", Enumerable.Repeat("same 1", 50).ToArray(), StringColumn.ModeConstant];
            yield return ["all null", new string[50], StringColumn.ModeConstant];
            yield return ["text without digits", Enumerable.Range(0, 50).Select(i => i % 2 == 0 ? "ok" : "fail").ToArray(), StringColumn.ModeDictionary];
            yield return ["few repeated numbered strings", Enumerable.Range(0, 300).Select(i => $"state {i % 3} code {i % 3 * 11 + 5} level {i % 3 * 7}").ToArray(), StringColumn.ModeDictionary];
            yield return ["a number per row", Enumerable.Range(0, 300).Select(i => $"processed {i * 7} items in {i % 50}.{i % 10} s").ToArray(), StringColumn.ModeTemplate];
            yield return ["null and empty with numbers", Enumerable.Range(0, 300).Select(i => i % 3 == 0 ? null : i % 3 == 1 ? "" : $"retry {i}").ToArray(), StringColumn.ModeTemplate];
            yield return ["above the slot value limit", Enumerable.Range(0, 4096).Select(i => string.Join(" ", Enumerable.Range(i, 65))).ToArray(), StringColumn.ModeDictionary];
            yield return ["above the column character limit", Enumerable.Range(0, 2100).Select(i => new string('w', 2000) + i).ToArray(), StringColumn.ModeDictionary];
        }

        [Theory]
        [MemberData(nameof(ChoiceCases))]
        public void The_encoder_chooses_the_mode_by_encoded_size(string name, string[] column, byte expected)
        {
            Assert.True(expected == StringColumn.ChooseMode(column), name);

            var sink = new ByteSink();
            StringColumn.Write(sink, column);
            var back = new string[column.Length];
            var reader = new ByteReader(sink.Written);
            StringColumn.Read(ref reader, back);
            Assert.Equal(column, back);
        }

        [Fact]
        public void The_encoder_writes_the_smaller_encoding_and_the_dictionary_on_a_tie()
        {
            int seed = Seed(18025);
            var random = new Random(seed);

            for (int run = 0; run < 500; run++)
            {
                var column = StringShapes.Column(random, random.Next(2, 200));
                if (column.All(s => s == column[0]))
                    continue;

                var dictionary = new ByteSink();
                StringColumn.WriteDictionary(dictionary, column);
                var template = new ByteSink();
                bool qualifies = StringTemplate.TryWrite(template, column);

                var chosen = new ByteSink();
                StringColumn.Write(chosen, column);

                var expected = qualifies && template.Length < dictionary.Length ? template.Written : dictionary.Written;
                Assert.True(expected.SequenceEqual(chosen.Written), $"seed {seed}, run {run}");
            }
        }

        // ------------------------------------------------------------------ untrusted bytes

        public static IEnumerable<object[]> CorruptColumns()
        {
            yield return ["template count 0", 2, Bytes(s => s.WriteVarUInt(0))];
            yield return ["template count above the rows", 2, Bytes(s => { s.WriteVarUInt(3); Template(s, "a"); Template(s, "b"); Template(s, "c"); Ints(s, 0, 1); })];
            yield return ["more slots than the cap", 1, Bytes(s => { s.WriteVarUInt(1); s.WriteVarUInt(StringTemplate.MaxSlotsPerTemplate + 2); })];
            yield return ["segment longer than the payload", 1, Bytes(s => { s.WriteVarUInt(1); s.WriteVarUInt(1); s.WriteVarUInt(100); s.WriteByte((byte)'a'); })];
            yield return ["segment not UTF-8", 1, Bytes(s => { s.WriteVarUInt(1); s.WriteVarUInt(1); s.WriteVarUInt(1); s.WriteByte(0xFF); Ints(s, 0); })];
            yield return ["template index out of range", 2, Bytes(s => { s.WriteVarUInt(1); Template(s, "a"); Ints(s, 0, 1); })];
            yield return ["negative template index", 1, Bytes(s => { s.WriteVarUInt(1); Template(s, "a"); Ints(s, -1); })];
            yield return ["slot columns missing", 1, Bytes(s => { s.WriteVarUInt(1); Template(s, "a", ""); Ints(s, 0); })];
            yield return ["M is long.MinValue", 2, Slots([long.MinValue, 1], [0, 0], [0, 0])];
            yield return ["F above the cap", 2, Slots([1, 1], [0, StringTemplate.MaxFractionDigits + 1], [0, 0])];
            yield return ["F negative", 2, Slots([1, 1], [-1, 0], [0, 0])];
            yield return ["Z above the cap", 2, Slots([1, 1], [0, 0], [StringTemplate.MaxLeadingZeros + 1, 0])];
            yield return ["Z negative", 2, Slots([1, 1], [0, 0], [0, -1])];
            yield return ["huge Z", 2, Slots([1, 1], [0, 0], [long.MaxValue, 0])];
            yield return ["huge F", 2, Slots([1, 1], [long.MaxValue, 0], [0, 0])];
        }

        [Theory]
        [MemberData(nameof(CorruptColumns))]
        public void A_template_column_that_breaks_a_bound_is_corrupt(string name, int rows, byte[] column)
        {
            var ex = Assert.Throws<ChunkFormatException>(() =>
            {
                var reader = new ByteReader(column);
                StringColumn.Read(ref reader, new string[rows]);
            });

            Assert.True(ex.Error == ChunkFormatError.Corrupt, name);
            AssertCleanFailure(ex);
        }

        [Fact]
        public void Slot_values_above_the_limit_are_corrupt_before_any_slot_array_is_allocated()
        {
            const int rows = ColumnRows;
            var column = Bytes(s =>
            {
                s.WriteVarUInt(1);
                Template(s, Enumerable.Repeat("", StringTemplate.MaxSlotsPerTemplate + 1).ToArray());
                Ints(s, new long[rows]);
            });

            AssertCorruptWithin(column, rows, 2 * 1024 * 1024, "slot values");
        }

        [Fact]
        public void A_string_above_the_length_limit_is_corrupt_before_it_is_built()
        {
            var at = Slots([1], [0], [0], new string('a', StringTemplate.MaxStringChars - 1));
            var reader = new ByteReader(at);
            var back = new string[1];
            StringColumn.Read(ref reader, back);
            Assert.Equal(StringTemplate.MaxStringChars, back[0].Length);

            AssertCorruptWithin(Slots([1], [0], [0], new string('a', StringTemplate.MaxStringChars)), 1, 4 * StringTemplate.MaxStringChars + 64 * 1024, "above");
            AssertCorruptWithin(Slots([1], [StringTemplate.MaxFractionDigits], [StringTemplate.MaxLeadingZeros], new string('a', StringTemplate.MaxStringChars - 100)), 1, 4 * StringTemplate.MaxStringChars + 64 * 1024, "above");
        }

        [Fact]
        public void A_column_above_the_character_limit_is_corrupt_before_any_string_is_built()
        {
            // 4,096 rows of one 2,000-character segment and a slot: a few kilobytes that would expand to 16 MB of strings.
            const int rows = ColumnRows;
            var column = Bytes(s =>
            {
                s.WriteVarUInt(1);
                Template(s, new string('a', 2000), "");
                Ints(s, new long[rows]);
                Ints(s, Enumerable.Repeat(1L, rows).ToArray());
                Ints(s, new long[rows]);
                Ints(s, new long[rows]);
            });

            Assert.True(column.Length < 3000);
            AssertCorruptWithin(column, rows, 2 * 1024 * 1024, "characters");
        }


        // ------------------------------------------------------------------ helpers

        private int Seed(int fallback)
        {
            int seed = int.TryParse(Environment.GetEnvironmentVariable("HSM_STRING_TEST_SEED"), out var s) ? s : fallback;
            output.WriteLine($"seed {seed} (set HSM_STRING_TEST_SEED to replay another)");
            return seed;
        }

        /// <summary>The column is corrupt with the given message; on .NET 8 the failed read also allocates under the bound.</summary>
        private static void AssertCorruptWithin(byte[] column, int rows, long maxAllocated, string message)
        {
#if NET
            long before = GC.GetAllocatedBytesForCurrentThread();
#endif
            var ex = Assert.Throws<ChunkFormatException>(() =>
            {
                var reader = new ByteReader(column);
                StringColumn.Read(ref reader, new string[rows]);
            });
#if NET
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.True(allocated < maxAllocated, $"allocated {allocated:N0} B before failing");
#endif

            Assert.Equal(ChunkFormatError.Corrupt, ex.Error);
            Assert.Contains(message, ex.Message);
        }

        /// <summary>A mode-2 column: one template "segment + slot + empty", the given M, F, Z columns.</summary>
        private static byte[] Slots(long[] m, long[] f, long[] z, string segment = "v") => Bytes(s =>
        {
            s.WriteVarUInt(1);
            Template(s, segment, "");
            Ints(s, new long[m.Length]);
            Ints(s, m);
            Ints(s, f);
            Ints(s, z);
        });

        private static byte[] Bytes(Action<ByteSink> body)
        {
            var sink = new ByteSink();
            sink.WriteByte(StringColumn.ModeTemplate);
            body(sink);
            return sink.Written.ToArray();
        }

        private static void Template(ByteSink sink, params string[] segments)
        {
            sink.WriteVarUInt((ulong)segments.Length);
            foreach (var segment in segments)
            {
                var bytes = StringColumn.StrictUtf8.GetBytes(segment);
                sink.WriteVarUInt((ulong)bytes.Length);
                sink.WriteBytes(bytes);
            }
        }

        private static void Ints(ByteSink sink, params long[] values) => IntColumn.Write(sink, values);

        /// <summary>A failure carries no inner exception other than a zstd or UTF-8 decoding one.</summary>
        private static void AssertCleanFailure(ChunkFormatException ex)
        {
            Assert.True(ex.InnerException is null or ZstdSharp.ZstdException or System.Text.DecoderFallbackException,
                $"unexpected inner exception: {ex.InnerException}");
        }
    }
}
