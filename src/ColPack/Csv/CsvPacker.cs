using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using ColPack.Batches;

namespace ColPack.Csv
{
    public sealed class CsvPackOptions
    {
        /// <summary>The field delimiter; null detects it from the first line (the most frequent of ; , tab |).</summary>
        public char? Delimiter { get; set; }

        /// <summary>The first line holds the column names (default). Without it the columns are named c1, c2, ...</summary>
        public bool HasHeader { get; set; } = true;

        /// <summary>Rows per batch (1..<see cref="TableBatchCodec.MaxRowsV2"/>).</summary>
        public int RowsPerBatch { get; set; } = 1 << 16;

        /// <summary>Batches encoded at once.</summary>
        public int Parallelism { get; set; } = Environment.ProcessorCount;

        /// <summary>Key/value pairs for the file's header (for example symbol=EURCHF).</summary>
        public IDictionary<string, string> Metadata { get; } = new SortedDictionary<string, string>(StringComparer.Ordinal);
    }


    public sealed class CsvPackResult
    {
        public ColPackSchema Schema { get; internal set; }

        public long Rows { get; internal set; }

        public int Batches { get; internal set; }

        /// <summary>The bytes of the CSV, which unpacking writes back exactly.</summary>
        public long CsvBytes { get; internal set; }

        public long FileBytes { get; internal set; }
    }


    /// <summary>A CSV that cannot be packed so that it unpacks to the same bytes; the message names the line.</summary>
    public sealed class CsvPackException : Exception
    {
        public CsvPackException(long line, string message) : base(line > 0 ? $"line {line}: {message}" : message)
        {
            Line = line;
        }

        public long Line { get; }
    }


    /// <summary>
    /// Packs a CSV into a ColPack file so that it unpacks to the same bytes. Two passes over the input: the first
    /// chooses each column's type and text form (int64, double, time by pattern, string; see <see cref="CsvColumn"/>);
    /// the second stores the values and formats every record back, refusing the CSV at the first record whose text
    /// would not come back byte for byte. Empty cells are nulls.
    /// </summary>
    public static class CsvPacker
    {
        public const string KeyDelimiter = "csv.delimiter";
        public const string KeyNewline = "csv.newline";
        public const string KeyHeader = "csv.header";
        public const string KeyFinalNewline = "csv.final_newline";
        public const string KeyBom = "csv.bom";
        public const string KeyBytes = "csv.bytes";


        /// <summary>Packs the CSV that <paramref name="openCsv"/> opens (it is called twice) into <paramref name="output"/>.</summary>
        public static CsvPackResult Pack(Func<Stream> openCsv, Stream output, CsvPackOptions options = null, TableBatchEncodeStats stats = null)
        {
            options ??= new CsvPackOptions();
            if (options.RowsPerBatch < 1 || options.RowsPerBatch > TableBatchCodec.MaxRowsV2)
                throw new ArgumentOutOfRangeException(nameof(options), $"rows per batch must be 1..{TableBatchCodec.MaxRowsV2}");

            byte delimiter = (byte)(options.Delimiter ?? DetectDelimiter(openCsv));
            var shape = Survey(openCsv, delimiter, options.HasHeader);

            var metadata = new Dictionary<string, string>(options.Metadata);
            metadata[KeyDelimiter] = ((char)delimiter).ToString();
            metadata[KeyNewline] = shape.Newline == 2 ? "crlf" : "lf";
            metadata[KeyFinalNewline] = shape.FinalNewline ? "1" : "0";
            metadata[KeyBom] = shape.Bom ? "1" : "0";
            if (shape.Header is not null)
                metadata[KeyHeader] = shape.Header;

            var schema = new ColPackSchema(shape.Columns.Select(c => c.ToSpec()).ToArray(), metadata);
            var result = new CsvPackResult { Schema = schema };

            using var writer = new ColPackWriter(output, schema, leaveOpen: true);
            using var input = openCsv();
            var reader = new CsvRecordReader(input, delimiter);
            reader.SkipBom();
            if (options.HasHeader)
                reader.Read();

            int columns = shape.Columns.Length;
            int rowsPerBatch = (int)Math.Min(options.RowsPerBatch, Math.Max(1, Math.Min(shape.Rows, TableBatchCodec.MaxCellsV2 / columns)));
            var builders = shape.Columns.Select(c => new ColumnBuilder(c.Type, rowsPerBatch)).ToArray();
            var pending = new List<TableBatch>();
            byte[] scratch = new byte[1 << 16];
            long row = 0;
            int inBatch = 0;

            while (reader.Read())
            {
                if (reader.FieldCount != columns)
                    throw new CsvPackException(reader.Line, $"{reader.FieldCount} fields, the first line has {columns}");

                for (int c = 0; c < columns; c++)
                    if (!shape.Columns[c].TryParse(reader.Raw(c), reader.Quoted(c), builders[c], inBatch))
                        throw new CsvPackException(reader.Line, $"column {shape.Columns[c].Name}: '{Text(reader.Raw(c))}' is not {shape.Columns[c].TextFormat} (it was in the first pass)");

                // The round trip: the record as it will be unpacked must be the record as it is.
                int length = FormatRow(shape.Columns, builders, inBatch, delimiter, ref scratch);
                if (!scratch.AsSpan(0, length).SequenceEqual(reader.Record))
                    throw new CsvPackException(reader.Line, $"the record would unpack as '{Text(scratch.AsSpan(0, length))}', not '{Text(reader.Record)}'");

                bool last = row == shape.Rows - 1;
                int expected = last ? (shape.FinalNewline ? shape.Newline : 0) : shape.Newline;
                if (reader.Newline != expected)
                    throw new CsvPackException(reader.Line, "the line break differs from the first line's");

                row++;
                if (++inBatch == rowsPerBatch)
                {
                    pending.Add(new TableBatch(0, builders.Select(b => b.Take(inBatch)).ToArray()));
                    inBatch = 0;
                    if (pending.Count >= Math.Max(1, options.Parallelism))
                        Flush(writer, pending, stats);
                }
            }

            if (row != shape.Rows)
                throw new CsvPackException(0, $"the second pass read {row} rows, the first {shape.Rows}: the input changed");

            if (inBatch > 0)
                pending.Add(new TableBatch(0, builders.Select(b => b.Take(inBatch)).ToArray()));
            Flush(writer, pending, stats);

            writer.TrailerMetadata[KeyBytes] = shape.Bytes.ToString(CultureInfo.InvariantCulture);
            writer.Complete();

            result.Rows = writer.RowCount;
            result.Batches = writer.BatchCount;
            result.CsvBytes = shape.Bytes;
            result.FileBytes = writer.BytesWritten;
            return result;
        }

        private static void Flush(ColPackWriter writer, List<TableBatch> pending, TableBatchEncodeStats stats)
        {
            if (pending.Count == 0)
                return;

            var encoded = new byte[pending.Count][];
            var partial = new TableBatchEncodeStats[pending.Count];
            Parallel.For(0, pending.Count, i =>
            {
                partial[i] = stats is null ? null : new TableBatchEncodeStats();
                encoded[i] = TableBatchCodec.Encode(pending[i], TableBatchCodec.FormatVersion2, partial[i]);
            });

            for (int i = 0; i < encoded.Length; i++)
            {
                writer.WriteEncodedBatch(encoded[i]);
                if (stats is not null)
                    Add(stats, partial[i]);
            }

            pending.Clear();
        }

        private static void Add(TableBatchEncodeStats total, TableBatchEncodeStats s)
        {
            total.TimeCoded += s.TimeCoded; total.Int64Coded += s.Int64Coded; total.DoubleCoded += s.DoubleCoded;
            total.TimeRaw += s.TimeRaw; total.Int64Raw += s.Int64Raw; total.DoubleRaw += s.DoubleRaw; total.StringCoded += s.StringCoded;
            total.ExceptionCells += s.ExceptionCells; total.DecimalKeptByExceptions += s.DecimalKeptByExceptions; total.DecimalGivenUp += s.DecimalGivenUp;
            total.NullCells += s.NullCells; total.Batches += s.Batches; total.Rows += s.Rows; total.StoredBytes += s.StoredBytes;
        }

        // Formats a row of the builders (as the unpacker formats a row of a batch).
        private static int FormatRow(CsvColumn[] columns, ColumnBuilder[] builders, int row, byte delimiter, ref byte[] buffer)
        {
            int position = 0;
            for (int c = 0; c < columns.Length; c++)
            {
                if (c > 0)
                {
                    if (position >= buffer.Length)
                        Array.Resize(ref buffer, buffer.Length * 2);
                    buffer[position++] = delimiter;
                }

                if (!columns[c].TryFormat(builders[c], row, ref buffer, ref position))
                    throw new CsvPackException(0, $"column {columns[c].Name}: a value has no text in its form");
            }
            return position;
        }

        internal static string Text(ReadOnlySpan<byte> bytes)
        {
            var text = System.Text.Encoding.UTF8.GetString(bytes.ToArray());
            return text.Length > 200 ? text.Substring(0, 200) + "..." : text;
        }


        // === The first pass ===

        private sealed class Shape
        {
            public CsvColumn[] Columns;
            public string Header;
            public int Newline = 1;
            public bool FinalNewline;
            public bool Bom;
            public long Rows;
            public long Bytes;
        }

        private static char DetectDelimiter(Func<Stream> openCsv)
        {
            using var input = openCsv();
            var buffer = new byte[1 << 16];
            int length = 0, n;
            while (length < buffer.Length && (n = input.Read(buffer, length, buffer.Length - length)) > 0)
                length += n;

            int end = Array.IndexOf(buffer, (byte)'\n', 0, length);
            if (end < 0)
                end = length;

            var counts = new Dictionary<char, int> { [';'] = 0, [','] = 0, ['\t'] = 0, ['|'] = 0 };
            bool quoted = false;
            for (int i = 0; i < end; i++)
            {
                char c = (char)buffer[i];
                if (c == '"')
                    quoted = !quoted;
                else if (!quoted && counts.ContainsKey(c))
                    counts[c]++;
            }

            var best = counts.OrderByDescending(p => p.Value).First();
            return best.Value > 0 ? best.Key : ',';
        }

        private static Shape Survey(Func<Stream> openCsv, byte delimiter, bool hasHeader)
        {
            var shape = new Shape();
            using var input = openCsv();
            var counting = new CountingStream(input);
            var reader = new CsvRecordReader(counting, delimiter);
            shape.Bom = reader.SkipBom();

            ColumnInference[] inference = null;
            string[] names = null;
            int lastNewline = 1;
            bool first = true;

            while (reader.Read())
            {
                if (first)
                {
                    first = false;
                    shape.Newline = reader.Newline == 2 ? 2 : 1;
                    lastNewline = reader.Newline;
                    names = new string[reader.FieldCount];

                    for (int c = 0; c < names.Length; c++)
                        names[c] = hasHeader ? HeaderName(reader.Raw(c), reader.Quoted(c), c) : "c" + (c + 1);

                    inference = names.Select(_ => new ColumnInference(delimiter)).ToArray();

                    if (hasHeader)
                    {
                        shape.Header = System.Text.Encoding.UTF8.GetString(reader.Record.ToArray());
                        if (!System.Text.Encoding.UTF8.GetBytes(shape.Header).AsSpan().SequenceEqual(reader.Record))
                            throw new CsvPackException(reader.Line, "the header line is not valid UTF-8");
                        if (reader.Newline != 0 && reader.Newline != shape.Newline)
                            throw new CsvPackException(reader.Line, "the line break differs from the first line's");
                        continue;
                    }
                }

                if (reader.FieldCount != inference.Length)
                    throw new CsvPackException(reader.Line, $"{reader.FieldCount} fields, the first line has {inference.Length}");

                for (int c = 0; c < inference.Length; c++)
                    inference[c].Add(reader.Raw(c), reader.Quoted(c));

                lastNewline = reader.Newline;
                shape.Rows++;
            }

            if (inference is null)
                throw new CsvPackException(0, "the input is empty");

            shape.FinalNewline = lastNewline != 0;
            shape.Columns = inference.Select((inf, c) => inf.Decide(names[c])).ToArray();
            shape.Bytes = counting.Count;
            return shape;
        }

        private static string HeaderName(ReadOnlySpan<byte> raw, bool quoted, int index)
        {
            string text = System.Text.Encoding.UTF8.GetString(raw.ToArray());
            if (quoted && text.Length >= 2 && text[text.Length - 1] == '"')
                text = text.Substring(1, text.Length - 2).Replace("\"\"", "\"");
            return text.Length > 0 ? text : "c" + (index + 1);
        }


        /// <summary>What the cells of one column allow, gathered over the first pass.</summary>
        private sealed class ColumnInference
        {
            private readonly byte _delimiter;
            private readonly CsvColumn _string;
            private readonly ColumnBuilder _scratch = new(TableColumnType.String, 1);
            private readonly byte[] _text = new byte[NumberText.MaxLength];
            private bool _any, _int = true, _time = true, _plain = true, _fixed = true, _minimal = true;
            private int _fixedDigits = -1;
            private TimeFormat _timeFormat;


            public ColumnInference(byte delimiter)
            {
                _delimiter = delimiter;
                _string = new CsvColumn("", CellKind.String, delimiter);
            }


            public void Add(ReadOnlySpan<byte> raw, bool quoted)
            {
                if (raw.Length == 0)
                    return;

                _any = true;

                if (_minimal && !_string.TryParse(raw, quoted, _scratch, 0))
                    _minimal = false;

                if (quoted)
                {
                    _int = _time = _plain = _fixed = false;
                    return;
                }

                if (_int && !NumberText.TryParseInt64(raw, out _))
                    _int = false;

                if (_time)
                {
                    if (_timeFormat is null)
                    {
                        string pattern = TimeFormat.Detect(raw);
                        if (pattern is null || !TimeFormat.TryCreate(pattern, out _timeFormat, out _))
                            _time = false;
                    }

                    if (_time && !_timeFormat.TryParse(raw, out _))
                        _time = false;
                }

                if (_plain || _fixed)
                {
                    if (!NumberText.TryParseDouble(raw, out double value, out int fraction))
                    {
                        _plain = _fixed = false;
                        return;
                    }

                    if (_plain && (!NumberText.TryFormatPlain(value, _text, out int written) || !_text.AsSpan(0, written).SequenceEqual(raw)))
                        _plain = false;

                    if (_fixed)
                    {
                        if (_fixedDigits < 0)
                            _fixedDigits = fraction;

                        if (fraction != _fixedDigits || fraction < 1 || !NumberText.TryFormatFixed(value, fraction, _text, out int w) || !_text.AsSpan(0, w).SequenceEqual(raw))
                            _fixed = false;
                    }
                }
            }

            public CsvColumn Decide(string name)
            {
                if (!_any || _int)
                    return new CsvColumn(name, CellKind.Int64, _delimiter);
                if (_time)
                    return new CsvColumn(name, CellKind.Time, _delimiter, time: _timeFormat);
                if (_plain)
                    return new CsvColumn(name, CellKind.DoublePlain, _delimiter);
                if (_fixed)
                    return new CsvColumn(name, CellKind.DoubleFixed, _delimiter, _fixedDigits);
                return new CsvColumn(name, _minimal ? CellKind.String : CellKind.StringRaw, _delimiter);
            }
        }


        /// <summary>Counts the bytes read through it.</summary>
        private sealed class CountingStream : Stream
        {
            private readonly Stream _inner;

            public CountingStream(Stream inner) => _inner = inner;

            public long Count { get; private set; }

            public override int Read(byte[] buffer, int offset, int count)
            {
                int n = _inner.Read(buffer, offset, count);
                Count += n;
                return n;
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => Count; set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
