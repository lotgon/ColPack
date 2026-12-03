using System;
using System.Text;
using ColPack.Batches;

namespace ColPack.Csv
{
    /// <summary>How the cells of one CSV column are stored and written back (the <see cref="ColumnSpec.TextFormat"/> of the column).</summary>
    internal enum CellKind
    {
        /// <summary><c>int</c>: canonical int64.</summary>
        Int64,
        /// <summary><c>plain</c>: a double in its shortest plain decimal.</summary>
        DoublePlain,
        /// <summary><c>fixed:n</c>: a double with exactly n fraction digits.</summary>
        DoubleFixed,
        /// <summary>A time pattern such as <c>yyyy-MM-dd HH:mm:ss.fff</c>.</summary>
        Time,
        /// <summary><c>csv</c>: the unquoted text; written quoted only when it has to be (and <c>""</c> for an empty string).</summary>
        String,
        /// <summary><c>raw</c>: the field's bytes as they are, quotes included (for cells quoted where they need not be).</summary>
        StringRaw,
    }


    /// <summary>One CSV column: what its cells are and how they go to and from text.</summary>
    internal sealed class CsvColumn
    {
        private readonly byte _delimiter;


        public CsvColumn(string name, CellKind kind, byte delimiter, int fixedDigits = 0, TimeFormat time = null)
        {
            Name = name;
            Kind = kind;
            _delimiter = delimiter;
            FixedDigits = fixedDigits;
            Time = time;
        }


        public string Name { get; }

        public CellKind Kind { get; }

        public int FixedDigits { get; }

        public TimeFormat Time { get; }

        public TableColumnType Type => Kind switch
        {
            CellKind.Int64 => TableColumnType.Int64,
            CellKind.DoublePlain or CellKind.DoubleFixed => TableColumnType.Double,
            CellKind.Time => TableColumnType.Time,
            _ => TableColumnType.String,
        };

        public ColumnSpec ToSpec() => new(Name, Type, Kind == CellKind.Time ? Time.Unit : "", TextFormat);

        public string TextFormat => Kind switch
        {
            CellKind.Int64 => "int",
            CellKind.DoublePlain => "plain",
            CellKind.DoubleFixed => "fixed:" + FixedDigits,
            CellKind.Time => Time.Pattern,
            CellKind.String => "csv",
            _ => "raw",
        };

        /// <summary>The column of a schema, for writing text; a column with an unknown text format gets the default of its type.</summary>
        public static CsvColumn FromSpec(ColumnSpec spec, byte delimiter)
        {
            string format = spec.TextFormat;

            switch (spec.Type)
            {
                case TableColumnType.Int64:
                    return new CsvColumn(spec.Name, CellKind.Int64, delimiter);

                case TableColumnType.Double:
                    if (format.StartsWith("fixed:", StringComparison.Ordinal) && int.TryParse(format.Substring(6), out int digits) && digits is >= 1 and <= 15)
                        return new CsvColumn(spec.Name, CellKind.DoubleFixed, delimiter, digits);
                    return new CsvColumn(spec.Name, CellKind.DoublePlain, delimiter);

                case TableColumnType.Time:
                    if (TimeFormat.TryCreate(format, out var time, out _) && time.Unit == spec.Unit)
                        return new CsvColumn(spec.Name, CellKind.Time, delimiter, time: time);
                    return new CsvColumn(spec.Name, CellKind.Time, delimiter, time: TimeFormat.Parse(DefaultPattern(spec.Unit)));

                default:
                    return new CsvColumn(spec.Name, format == "raw" ? CellKind.StringRaw : CellKind.String, delimiter);
            }
        }

        public static string DefaultPattern(string unit) => unit switch
        {
            "s" => "yyyy-MM-dd HH:mm:ss",
            "ms" => "yyyy-MM-dd HH:mm:ss.fff",
            "us" => "yyyy-MM-dd HH:mm:ss.ffffff",
            "100ns" => "yyyy-MM-dd HH:mm:ss.fffffff",
            _ => "yyyy-MM-dd HH:mm:ss.fffffffff",
        };


        // === Text to value ===

        /// <summary>Parses a cell into row <paramref name="row"/> of <paramref name="builder"/>; false when the cell is not of this column's form.</summary>
        public bool TryParse(ReadOnlySpan<byte> raw, bool quoted, ColumnBuilder builder, int row)
        {
            if (raw.Length == 0)
            {
                builder.SetNull(row);
                return true;
            }

            switch (Kind)
            {
                case CellKind.Int64:
                    if (quoted || !NumberText.TryParseInt64(raw, out long l))
                        return false;
                    builder.Int64[row] = l;
                    return true;

                case CellKind.DoublePlain:
                case CellKind.DoubleFixed:
                    if (quoted || !NumberText.TryParseDouble(raw, out double d, out int fraction) || Kind == CellKind.DoubleFixed && fraction != FixedDigits)
                        return false;
                    builder.Double[row] = d;
                    return true;

                case CellKind.Time:
                    if (quoted || !Time.TryParse(raw, out long t))
                        return false;
                    builder.Int64[row] = t;
                    return true;

                case CellKind.String:
                    if (!TryUnquote(raw, quoted, out string s))
                        return false;
                    builder.String[row] = s;
                    return true;

                default:
                    builder.String[row] = Decode(raw);
                    return true;
            }
        }


        // === Value to text ===

        /// <summary>The longest text of a value of this column, for buffer sizing; strings are measured one by one.</summary>
        public int MaxNumericLength => Kind == CellKind.Time ? Time.Width : NumberText.MaxLength;

        /// <summary>Writes the text of row <paramref name="row"/> of <paramref name="column"/>; false when the value has no text in this column's form.</summary>
        public bool TryFormat(TableBatchColumn column, int row, ref byte[] buffer, ref int position) =>
            column.IsNull(row) || TryFormatValue(column.Int64Values is null ? 0 : column.Int64Values[row], column.DoubleValues is null ? 0 : column.DoubleValues[row],
                column.StringValues?[row], ref buffer, ref position);

        /// <summary>Writes the text of row <paramref name="row"/> of a builder.</summary>
        public bool TryFormat(ColumnBuilder column, int row, ref byte[] buffer, ref int position) =>
            column.IsNull(row) || TryFormatValue(column.Int64 is null ? 0 : column.Int64[row], column.Double is null ? 0 : column.Double[row],
                column.String?[row], ref buffer, ref position);

        private bool TryFormatValue(long int64, double dbl, string str, ref byte[] buffer, ref int position)
        {
            if (Kind is CellKind.String or CellKind.StringRaw)
            {
                int needed = Encoding.UTF8.GetMaxByteCount(str.Length) * 2 + 2;
                Ensure(ref buffer, position, needed);

                if (Kind == CellKind.StringRaw)
                {
                    position += Encoding.UTF8.GetBytes(str, 0, str.Length, buffer, position);
                    return true;
                }

                position += Quote(str, buffer, position);
                return true;
            }

            Ensure(ref buffer, position, NumberText.MaxLength);
            var destination = buffer.AsSpan(position);
            int written;

            switch (Kind)
            {
                case CellKind.Int64:
                    written = NumberText.FormatInt64(int64, destination);
                    break;
                case CellKind.DoublePlain:
                    if (!NumberText.TryFormatPlain(dbl, destination, out written, ref _plainDigits))
                        return false;
                    break;
                case CellKind.DoubleFixed:
                    if (!NumberText.TryFormatFixed(dbl, FixedDigits, destination, out written))
                        return false;
                    break;
                default:
                    if (!Time.TryFormat(int64, destination, out written))
                        return false;
                    break;
            }

            position += written;
            return true;
        }

        // The fraction digits of the last plain double written: a hint only (threads may race on it; any value gives the same text).
        private int _plainDigits = -1;

        private static void Ensure(ref byte[] buffer, int position, int needed)
        {
            if (buffer.Length - position < needed)
                Array.Resize(ref buffer, Math.Max(buffer.Length * 2, position + needed));
        }


        // === Strings ===

        private static readonly UTF8Encoding StrictUtf8 = new(false, true);

        private static string Decode(ReadOnlySpan<byte> bytes)
        {
            try
            {
                return Format.Compat.GetString(StrictUtf8, bytes);
            }
            catch (DecoderFallbackException)
            {
                return null; // not UTF-8: the round trip of the packer refuses the record
            }
        }

        private bool NeedsQuotes(string s)
        {
            if (s.Length == 0)
                return true; // "" tells an empty string from a null cell
            foreach (char c in s)
                if (c == _delimiter || c == '"' || c == '\r' || c == '\n')
                    return true;
            return false;
        }

        // A string cell as it is written: plain, or quoted with inner quotes doubled when it has to be.
        private int Quote(string s, byte[] buffer, int position)
        {
            if (!NeedsQuotes(s))
                return Encoding.UTF8.GetBytes(s, 0, s.Length, buffer, position);

            int start = position;
            buffer[position++] = (byte)'"';
            var bytes = Encoding.UTF8.GetBytes(s);
            foreach (var b in bytes)
            {
                buffer[position++] = b;
                if (b == '"')
                    buffer[position++] = b;
            }
            buffer[position++] = (byte)'"';
            return position - start;
        }

        // The value of a string cell, when the cell is exactly how Quote writes that value.
        private bool TryUnquote(ReadOnlySpan<byte> raw, bool quoted, out string value)
        {
            value = null;

            if (!quoted)
            {
                foreach (var b in raw)
                    if (b == '"' || b == '\r')
                        return false;
                value = Decode(raw);
                return value is not null && !NeedsQuotes(value);
            }

            if (raw.Length < 2 || raw[raw.Length - 1] != '"')
                return false;

            var inner = raw.Slice(1, raw.Length - 2);
            var unescaped = new byte[inner.Length];
            int n = 0;

            for (int i = 0; i < inner.Length; i++)
            {
                if (inner[i] == '"')
                {
                    if (i + 1 >= inner.Length || inner[i + 1] != '"')
                        return false;
                    i++;
                }
                unescaped[n++] = inner[i];
            }

            value = Decode(unescaped.AsSpan(0, n));
            return value is not null && NeedsQuotes(value);
        }
    }


    /// <summary>The values of one column for the rows of a batch being built.</summary>
    internal sealed class ColumnBuilder
    {
        private readonly TableColumnType _type;
        private byte[] _nullMap;


        public ColumnBuilder(TableColumnType type, int capacity)
        {
            _type = type;
            switch (type)
            {
                case TableColumnType.Double: Double = new double[capacity]; break;
                case TableColumnType.String: String = new string[capacity]; break;
                default: Int64 = new long[capacity]; break;
            }
        }


        public long[] Int64 { get; }

        public double[] Double { get; }

        public string[] String { get; }

        public void SetNull(int row)
        {
            _nullMap ??= new byte[TableNullMap.ByteLength(Capacity)];
            TableNullMap.SetNull(_nullMap, row);

            if (Int64 is not null) Int64[row] = 0;
            else if (Double is not null) Double[row] = 0;
            else String[row] = null;
        }

        public bool IsNull(int row) => _nullMap is not null && TableNullMap.IsNull(_nullMap, row);

        private int Capacity => Int64?.Length ?? Double?.Length ?? String.Length;

        /// <summary>The column of the first <paramref name="rows"/> rows; the builder starts over empty.</summary>
        public TableBatchColumn Take(int rows)
        {
            byte[] map = null;
            if (_nullMap is not null)
            {
                map = new byte[TableNullMap.ByteLength(rows)];
                Array.Copy(_nullMap, map, map.Length);
                if ((rows & 7) != 0)
                    map[map.Length - 1] &= (byte)((1 << (rows & 7)) - 1);
                bool any = false;
                foreach (var b in map)
                    any |= b != 0;
                if (!any)
                    map = null;
                Array.Clear(_nullMap, 0, _nullMap.Length);
            }

            return _type switch
            {
                TableColumnType.Double => TableBatchColumn.Double(Slice(Double, rows), map),
                TableColumnType.String => TableBatchColumn.String(Slice(String, rows), map),
                _ => new TableBatchColumn(_type, Slice(Int64, rows), null, map),
            };
        }

        private static T[] Slice<T>(T[] values, int rows)
        {
            var copy = new T[rows];
            Array.Copy(values, copy, rows);
            return copy;
        }
    }
}
