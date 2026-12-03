using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using ColPack.Format;
using ZstdSharp;

namespace ColPack.Batches
{
    /// <summary>
    /// Encodes the rows of one table into a batch and decodes it back. Pure functions, safe to call concurrently. The
    /// byte layout is specified in <c>docs/batch-format.md</c>; it reuses the integer, double and string coders of HSM
    /// sealed history.
    /// <para>
    /// Two format versions. Format 1 is the batch of HSM table sensors, byte for byte (its golden batches are tests
    /// here): at most 4,096 rows and 255 columns of time, int64 and double, the first the time without nulls. Format 2
    /// lifts those limits (up to <see cref="MaxRowsV2"/> rows and <see cref="MaxColumnsV2"/> columns), adds string
    /// columns and lets any column, the first included, hold nulls. <c>Encode</c> writes the version asked;
    /// <see cref="Decode"/> reads both.
    /// </para>
    /// <para>
    /// Versioning: the format version changes when a reader of the current version could not decode the new batches
    /// correctly; <see cref="EncoderRevision"/> changes whenever the bytes written for the same rows change but stay
    /// decodable. Readers refuse an unknown format version and ignore the encoder revision.
    /// </para>
    /// </summary>
    public static class TableBatchCodec
    {
        /// <summary>The format of HSM table sensors (ADR-0021).</summary>
        public const byte FormatVersion1 = 1;

        /// <summary>Larger batches, string columns, nulls in every column.</summary>
        public const byte FormatVersion2 = 2;

        /// <summary>The newest format version this build writes and reads.</summary>
        public const byte LatestFormatVersion = FormatVersion2;

        /// <summary>
        /// The revision of the encoder in this build. Bump it (and add a golden set) whenever the bytes the encoder
        /// writes for the same rows change while a reader of the same format version still decodes them.
        /// </summary>
        public const byte EncoderRevision = 1;

        /// <summary>The largest number of rows in one batch of format 1.</summary>
        public const int MaxRows = 4096;

        /// <summary>The largest number of columns in one batch of format 1 (the column count is one byte).</summary>
        public const int MaxColumns = 255;

        /// <summary>The largest number of rows in one batch of format 2.</summary>
        public const int MaxRowsV2 = 1 << 20;

        /// <summary>The largest number of columns in one batch of format 2 (the column count is two bytes).</summary>
        public const int MaxColumnsV2 = ushort.MaxValue;

        /// <summary>The largest rows × columns of one batch of format 2: bounds what a decoder allocates for the values (128 MiB of 8-byte cells).</summary>
        public const int MaxCellsV2 = 1 << 24;

        /// <summary>What a payload of format 2 may hold above 16 bytes per cell, for the strings of its string columns.</summary>
        public const int StringAllowanceV2 = 64 << 20;

        public const int HeaderSize = 48;

        internal const byte Magic0 = (byte)'H';
        internal const byte Magic1 = (byte)'T';

        internal const byte FlagZstd = 0x01;

        /// <summary>Format 2: the first column is a time or int64 column without nulls, and the header holds its minimum and maximum.</summary>
        internal const byte FlagKeyRange = 0x02;

        /// <summary>The zstd level of the stored frame. Part of the encoder: another level is another encoder revision.</summary>
        internal const int ZstdLevel = 15;

        /// <summary>The zstd level at which a column's coded stream is compared with its raw form. Part of the encoder.</summary>
        internal const int ChoiceZstdLevel = 1;

        // Stream encodings: the first byte of every column stream.
        internal const byte EncodingRaw = 0;
        internal const byte EncodingInt = 1;
        internal const byte EncodingDouble = 2;
        internal const byte EncodingString = 3;

        private const int ChecksumOffset = 44;
        private const uint ZstdFrameMagic = 0xFD2FB528;


        /// <summary>The largest number of rows a batch of <paramref name="formatVersion"/> holds.</summary>
        public static int MaxRowsOf(byte formatVersion) => formatVersion == FormatVersion1 ? MaxRows : MaxRowsV2;

        /// <summary>At most this many values of a double column of <paramref name="count"/> present values are set aside as exceptions.</summary>
        public static int MaxExceptions(int count) => Math.Max(1, count / 256);

        /// <summary>
        /// The largest payload a batch of format 1 with <paramref name="rows"/> rows and <paramref name="columns"/> columns
        /// may declare. The encoder never writes more (every column stream is below 16 bytes per row plus 1 KiB); the
        /// reader refuses a header that declares more before it allocates anything.
        /// </summary>
        public static int MaxPayloadLength(int rows, int columns) => checked(columns * (rows * 16 + 1024));

        /// <summary>The largest payload of a batch of format 2: as format 1, plus <see cref="StringAllowanceV2"/> for strings.</summary>
        public static int MaxPayloadLengthV2(int rows, int columns) => checked((int)((long)columns * (rows * 16L + 1024) + StringAllowanceV2));

        private static int MaxPayloadOf(byte version, int rows, int columns) =>
            version == FormatVersion1 ? MaxPayloadLength(rows, columns) : MaxPayloadLengthV2(rows, columns);


        /// <summary>
        /// Encodes one batch in format 1 (the HSM table batch). Throws <see cref="ArgumentException"/> for rows outside
        /// its rules: 1 to <see cref="MaxRows"/> rows, 1 to <see cref="MaxColumns"/> columns of time, int64 or double,
        /// the first of type time without null rows, every column as long as the first with the values array of its
        /// type, every null map of <see cref="TableNullMap.ByteLength"/> bytes with its padding bits zero.
        /// </summary>
        public static byte[] Encode(TableBatch batch, TableBatchEncodeStats stats = null) => Encode(batch, FormatVersion1, stats);

        /// <summary>
        /// Encodes one batch in the format version given. Format 2 takes 1 to <see cref="MaxRowsV2"/> rows, 1 to
        /// <see cref="MaxColumnsV2"/> columns, at most <see cref="MaxCellsV2"/> cells, string columns, and nulls in any
        /// column; a string must have no lone surrogate. Throws <see cref="ArgumentException"/> otherwise.
        /// </summary>
        public static byte[] Encode(TableBatch batch, byte formatVersion, TableBatchEncodeStats stats = null)
        {
            Compat.ThrowIfNull(batch, nameof(batch));

            if (formatVersion != FormatVersion1 && formatVersion != FormatVersion2)
                throw new ArgumentOutOfRangeException(nameof(formatVersion), formatVersion, "this build writes format versions 1 and 2");

            Validate(batch, formatVersion);

            int rows = batch.RowCount;
            int columns = batch.Columns.Count;
            int maxPayload = MaxPayloadOf(formatVersion, rows, columns);
            var payload = new ByteSink(Math.Min(maxPayload, rows * columns * 4 + 64), maxPayload);

            long first = 0, last = 0;
            bool keyRange;

            try
            {
                if (formatVersion == FormatVersion1)
                {
                    using var chooser = new Compressor(ChoiceZstdLevel);

                    for (int c = 0; c < columns; c++)
                        payload.WriteByte((byte)batch.Columns[c].Type);

                    WriteIntStream(payload, batch.Time, chooser, stats, time: true);

                    for (int c = 1; c < columns; c++)
                        WriteColumn(payload, batch.Columns[c], rows, chooser, stats, time: false);

                    keyRange = true;
                }
                else
                {
                    ColumnSections.Write(payload, batch, stats);
                    keyRange = HasKeyRange(batch.Columns[0]);
                }
            }
            catch (PayloadTooLargeException ex)
            {
                throw new ArgumentException($"The batch needs a payload above the {maxPayload} bytes its rows and columns allow; split it into smaller batches.", nameof(batch), ex);
            }

            if (keyRange)
                (first, last) = MinMax(batch.Columns[0].Int64Values);

            // Format 2 compresses each column's section alone; format 1 compresses the whole payload.
            var result = Assemble(payload.Written, formatVersion, batch.SchemaId, rows, columns, first, last, keyRange,
                allowCompression: formatVersion == FormatVersion1);

            if (stats is not null)
            {
                stats.Batches++;
                stats.Rows += rows;
                stats.StoredBytes += result.Length;
            }

            return result;
        }

        /// <summary>Reads and verifies the header (magic, version, lengths, checksum, field ranges, the zstd frame's shape) without decompressing.</summary>
        public static TableBatchHeader ReadHeader(ReadOnlySpan<byte> batch) => ParseHeader(batch);

        /// <summary>
        /// Decodes a batch of any supported format into its rows, in the order they were encoded. Throws
        /// <see cref="TableBatchFormatException"/> for anything wrong; never returns an empty or partial batch. Every size
        /// is checked against the header's row and column counts before it is allocated.
        /// </summary>
        public static TableBatch Decode(ReadOnlySpan<byte> batch) => Decode(batch, null);

        /// <summary>
        /// Decodes only the columns whose <paramref name="wanted"/> entry is true (every column when null); the others are
        /// null in the result. In format 2 the columns not wanted are not decompressed; format 1 decodes them all.
        /// The checksum covers the whole batch either way.
        /// </summary>
        public static TableBatch Decode(ReadOnlySpan<byte> batch, bool[] wanted)
        {
            var header = ParseHeader(batch);

            if (wanted is not null && wanted.Length != header.ColumnCount)
                throw new ArgumentException($"the batch has {header.ColumnCount} columns, the selection {wanted.Length}", nameof(wanted));

            if (header.FormatVersion == FormatVersion2)
                return ReadColumnsV2(batch.Slice(HeaderSize), header, wanted);

            return Select(DecodeV1(batch, header), wanted);
        }

        private static TableBatch Select(TableBatch batch, bool[] wanted)
        {
            if (wanted is null)
                return batch;
            var columns = new TableBatchColumn[batch.Columns.Count];
            for (int c = 0; c < columns.Length; c++)
                columns[c] = wanted[c] ? batch.Columns[c] : null;
            return new TableBatch(batch.SchemaId, columns, batch.RowCount);
        }

        private static TableBatch ReadColumnsV2(ReadOnlySpan<byte> payload, TableBatchHeader header, bool[] wanted)
        {
            // The first column is always decoded when the header has a key range: the range is checked against it.
            bool[] decode = wanted;
            if (wanted is not null && header.HasKeyRange && !wanted[0])
            {
                decode = (bool[])wanted.Clone();
                decode[0] = true;
            }

            var columns = ColumnSections.Read(payload, header.RowCount, header.ColumnCount, decode);
            CheckKeyRange(columns[0], header);

            if (decode != wanted)
                columns[0] = null;

            return new TableBatch(header.SchemaId, columns, header.RowCount);
        }

        private static void CheckKeyRange(TableBatchColumn first, TableBatchHeader header)
        {
            if (first is null)
                return; // not decoded: the header has no key range and the first column was not asked for

            bool keyRange = HasKeyRange(first);
            if (keyRange != header.HasKeyRange)
                throw Error(TableBatchFormatError.HeaderMismatch, keyRange
                    ? "the first column is a time or int64 column without nulls, but the header has no key range"
                    : "the header has a key range, but the first column is not a time or int64 column without nulls");

            if (keyRange)
            {
                var (min, max) = MinMax(first.Int64Values);
                if (min != header.FirstTime || max != header.LastTime)
                    throw Error(TableBatchFormatError.HeaderMismatch, "the first column does not have the header's first and last time");
            }
        }

        private static TableBatch DecodeV1(ReadOnlySpan<byte> batch, TableBatchHeader header)
        {
            var stored = batch.Slice(HeaderSize);
            byte[] rented = null;

            try
            {
                ReadOnlySpan<byte> payload;

                if (!header.Compressed)
                {
                    payload = stored;
                }
                else
                {
                    rented = ArrayPool<byte>.Shared.Rent(header.PayloadLength);
                    payload = Decompress(stored, rented.AsSpan(0, header.PayloadLength));
                }

                return ReadPayload(payload, header);
            }
            finally
            {
                if (rented is not null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
        }


        // === Encoding ===

        private static bool HasKeyRange(TableBatchColumn first)
        {
            if (first.Type is not (TableColumnType.Time or TableColumnType.Int64))
                return false;

            if (first.NullMap is { } map)
                foreach (var b in map)
                    if (b != 0)
                        return false;

            return true;
        }

        private static void Validate(TableBatch batch, byte version)
        {
            var columns = batch.Columns;
            int maxColumns = version == FormatVersion1 ? MaxColumns : MaxColumnsV2;
            int maxRows = MaxRowsOf(version);

            if (columns.Count < 1 || columns.Count > maxColumns)
                throw new ArgumentException($"A batch of format {version} has 1 to {maxColumns} columns, not {columns.Count}.", nameof(batch));

            for (int c = 0; c < columns.Count; c++)
                if (columns[c] is null)
                    throw new ArgumentException($"Column {c} is null.", nameof(batch));

            if (version == FormatVersion1 && (columns[0].Type != TableColumnType.Time || columns[0].Int64Values is null))
                throw new ArgumentException("The first column of a batch of format 1 is the time, with its ticks in Int64Values.", nameof(batch));

            int rows = columns[0].Length;
            if (rows < 1 || rows > maxRows)
                throw new ArgumentException($"A batch of format {version} holds 1 to {maxRows} rows, not {rows}.", nameof(batch));

            if (version == FormatVersion2 && (long)rows * columns.Count > MaxCellsV2)
                throw new ArgumentException($"A batch of format 2 holds at most {MaxCellsV2} cells, not {rows} x {columns.Count}.", nameof(batch));

            int mapLength = TableNullMap.ByteLength(rows);

            for (int c = 0; c < columns.Count; c++)
            {
                var column = columns[c];

                switch (column.Type)
                {
                    case TableColumnType.Time or TableColumnType.Int64:
                        if (column.Int64Values?.Length != rows)
                            throw new ArgumentException($"Column {c} ({column.Type}) needs {rows} values in Int64Values.", nameof(batch));
                        break;
                    case TableColumnType.Double:
                        if (column.DoubleValues?.Length != rows)
                            throw new ArgumentException($"Column {c} (Double) needs {rows} values in DoubleValues.", nameof(batch));
                        break;
                    case TableColumnType.String when version >= FormatVersion2:
                        if (column.StringValues?.Length != rows)
                            throw new ArgumentException($"Column {c} (String) needs {rows} values in StringValues.", nameof(batch));
                        for (int r = 0; r < rows; r++)
                            if (!column.IsNull(r) && !StringColumn.IsRepresentable(column.StringValues[r]))
                                throw new ArgumentException($"Column {c} row {r}: the string has a lone UTF-16 surrogate.", nameof(batch));
                        break;
                    default:
                        throw new ArgumentException($"Column {c} has the type {(int)column.Type}, which format {version} does not have.", nameof(batch));
                }

                if (column.NullMap is not { } map)
                    continue;

                if (map.Length != mapLength)
                    throw new ArgumentException($"The null map of column {c} has {map.Length} bytes; {rows} rows need {mapLength}.", nameof(batch));

                if ((rows & 7) != 0 && map[map.Length - 1] >> (rows & 7) != 0)
                    throw new ArgumentException($"The null map of column {c} has padding bits set.", nameof(batch));

                if (version == FormatVersion1 && c == 0 && Array.Exists(map, b => b != 0))
                    throw new ArgumentException("The time column of a batch of format 1 has no null rows.", nameof(batch));
            }
        }

        // A column with its presence: the presence, then the stream of its present values when there is one.
        private static void WriteColumn(ByteSink payload, TableBatchColumn column, int rows, Compressor chooser, TableBatchEncodeStats stats, bool time)
        {
            var present = new bool[rows];
            int count = 0;

            for (int r = 0; r < rows; r++)
            {
                present[r] = !column.IsNull(r);
                if (present[r])
                    count++;
            }

            Presence.Write(payload, present);

            if (stats is not null)
                stats.NullCells += rows - count;

            if (count == 0)
                return;

            switch (column.Type)
            {
                case TableColumnType.Double:
                    {
                        var bits = new ulong[count];
                        for (int r = 0, i = 0; r < rows; r++)
                            if (present[r])
                                bits[i++] = (ulong)BitConverter.DoubleToInt64Bits(column.DoubleValues[r]);

                        WriteDoubleColumn(payload, bits, chooser, stats);
                        break;
                    }

                case TableColumnType.String:
                    {
                        var values = new string[count];
                        for (int r = 0, i = 0; r < rows; r++)
                            if (present[r])
                                values[i++] = column.StringValues[r];

                        payload.WriteByte(EncodingString);
                        StringColumn.Write(payload, values);

                        if (stats is not null)
                            stats.StringCoded++;
                        break;
                    }

                default:
                    {
                        var values = new long[count];
                        for (int r = 0, i = 0; r < rows; r++)
                            if (present[r])
                                values[i++] = column.Int64Values[r];

                        WriteIntStream(payload, values, chooser, stats, time);
                        break;
                    }
            }
        }

        // Time and int64 values: the rule (one constant, or varints of the first difference) against raw values, the
        // smaller after zstd at the choice level; a tie keeps the rule.
        private static void WriteIntStream(ByteSink payload, long[] values, Compressor chooser, TableBatchEncodeStats stats, bool time)
        {
            var rule = new ByteSink(values.Length * 3 + 16);
            rule.WriteByte(EncodingInt);

            if (IntColumn.IsConstant(values))
                IntColumn.Write(rule, values);
            else
                IntColumn.WriteVarint(rule, values, IntColumn.OrderDelta);

            var raw = RawStream(LittleEndianBytes(values));
            bool useRaw = Smaller(chooser, raw, rule.Written);

            payload.WriteBytes(useRaw ? raw : rule.Written);

            if (stats is not null)
            {
                if (time)
                {
                    if (useRaw) stats.TimeRaw++; else stats.TimeCoded++;
                }
                else
                {
                    if (useRaw) stats.Int64Raw++; else stats.Int64Coded++;
                }
            }
        }

        // Double values: an exception list, then one stream. The rule: the decimal mode with varints of the first
        // difference of the mantissas when every value (or every value but at most MaxExceptions) is a decimal of 0..15
        // digits; otherwise the double coder's own choice. Raw values (with no exception) when they are smaller after
        // zstd at the choice level; a tie keeps the rule.
        private static void WriteDoubleColumn(ByteSink payload, ulong[] bits, Compressor chooser, TableBatchEncodeStats stats)
        {
            var rule = new ByteSink(bits.Length * 3 + 16);
            var (keptByExceptions, writesDecimal, givenUp, exceptionCount) = WriteDoubleRule(rule, bits, null);

            var raw = new ByteSink(bits.Length * 8 + 2);
            raw.WriteVarUInt(0);
            raw.WriteBytes(RawStream(LittleEndianBytes(bits)));

            bool useRaw = Smaller(chooser, raw.Written, rule.Written);
            payload.WriteBytes(useRaw ? raw.Written : rule.Written);

            // Counted from what was stored. A column kept in the decimal mode by exceptions counts so only when the decimal
            // writer after its exceptions is what was written (not raw, not a constant left after the exceptions). A column
            // that gave the decimal mode up is stored without it either way, coded by the double coder or raw.
            if (stats is not null)
            {
                if (useRaw)
                {
                    stats.DoubleRaw++;
                }
                else
                {
                    stats.DoubleCoded++;

                    if (keptByExceptions && writesDecimal)
                    {
                        stats.DecimalKeptByExceptions++;
                        stats.ExceptionCells += exceptionCount;
                    }
                }

                if (givenUp)
                    stats.DecimalGivenUp++;
            }
        }

        /// <summary>
        /// Writes the rule's stream of a double column (the exception list, then the double coder's stream). With
        /// <paramref name="stats"/> (format 2) the decimal counters count this stream, whether or not it is the one stored.
        /// </summary>
        internal static (bool KeptByExceptions, bool WritesDecimal, bool GivenUp, int ExceptionCount) WriteDoubleRule(ByteSink rule, ulong[] bits, TableBatchEncodeStats stats)
        {
            var exceptions = new List<int>();
            var clean = bits;
            var mantissas = new long[bits.Length];
            bool constant = IsConstant(bits);
            bool isDecimal = false;
            bool keptByExceptions = false, givenUp = false;
            int exponent = -1;

            if (!constant)
            {
                if (DoubleColumn.TryFindDecimalExponent(bits, mantissas, out exponent))
                {
                    isDecimal = true;
                }
                else if (DoubleColumn.TryFindDecimalExponent(bits, MaxExceptions(bits.Length), exceptions, out _))
                {
                    clean = Without(bits, exceptions);
                    mantissas = new long[clean.Length];
                    // Every value left fits the exponent found; the smallest that fits them all may be smaller still.
                    isDecimal = DoubleColumn.TryFindDecimalExponent(clean, mantissas, out exponent);
                    if (!isDecimal)
                        throw new InvalidOperationException("The values left after the exceptions have no decimal exponent.");

                    keptByExceptions = true;
                }
                else
                {
                    givenUp = true;
                }
            }

            rule.WriteVarUInt((ulong)exceptions.Count);

            int previous = 0;
            foreach (var index in exceptions)
            {
                rule.WriteVarUInt((ulong)(index - previous));
                previous = index;
                rule.WriteUInt64(bits[index]);
            }

            rule.WriteByte(EncodingDouble);

            bool writesDecimal = isDecimal && !IsConstant(clean);

            if (writesDecimal)
                DoubleColumn.WriteDecimal(rule, mantissas, exponent);
            else
                DoubleColumn.Write(rule, clean);

            if (stats is not null)
            {
                if (keptByExceptions && writesDecimal)
                {
                    stats.DecimalKeptByExceptions++;
                    stats.ExceptionCells += exceptions.Count;
                }

                if (givenUp)
                    stats.DecimalGivenUp++;
            }

            return (keptByExceptions, writesDecimal, givenUp, exceptions.Count);
        }

        private static bool Smaller(Compressor chooser, ReadOnlySpan<byte> raw, ReadOnlySpan<byte> rule)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(Compressor.GetCompressBound(Math.Max(raw.Length, rule.Length)));

            try
            {
                int rawSize = chooser.Wrap(raw, buffer);
                int ruleSize = chooser.Wrap(rule, buffer);
                return rawSize < ruleSize;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static byte[] RawStream(ReadOnlySpan<byte> littleEndianValues)
        {
            var stream = new byte[1 + littleEndianValues.Length];
            stream[0] = EncodingRaw;
            littleEndianValues.CopyTo(stream.AsSpan(1));
            return stream;
        }

        private static byte[] LittleEndianBytes(long[] values)
        {
            var bytes = new byte[values.Length * 8];
            for (int i = 0; i < values.Length; i++)
                BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(i * 8), values[i]);
            return bytes;
        }

        private static byte[] LittleEndianBytes(ulong[] values)
        {
            var bytes = new byte[values.Length * 8];
            for (int i = 0; i < values.Length; i++)
                BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(i * 8), values[i]);
            return bytes;
        }

        private static ulong[] Without(ulong[] bits, List<int> exceptions)
        {
            var result = new ulong[bits.Length - exceptions.Count];
            for (int i = 0, e = 0, o = 0; i < bits.Length; i++)
            {
                if (e < exceptions.Count && exceptions[e] == i)
                    e++;
                else
                    result[o++] = bits[i];
            }
            return result;
        }

        private static bool IsConstant(ulong[] bits)
        {
            for (int i = 1; i < bits.Length; i++)
                if (bits[i] != bits[0])
                    return false;
            return true;
        }

        private static (long First, long Last) MinMax(long[] time)
        {
            long first = time[0], last = time[0];
            foreach (var t in time)
            {
                if (t < first) first = t;
                if (t > last) last = t;
            }
            return (first, last);
        }

        /// <summary>Wraps a payload of format 1 into a batch (tests of the reader build damaged batches with it).</summary>
        internal static byte[] Assemble(ReadOnlySpan<byte> payload, uint schemaId, int rows, int columns, long first, long last, bool allowCompression = true) =>
            Assemble(payload, FormatVersion1, schemaId, rows, columns, first, last, keyRange: true, allowCompression);

        /// <summary>Wraps a payload into a batch: the header, zstd when it makes the payload smaller, the checksum.</summary>
        internal static byte[] Assemble(ReadOnlySpan<byte> payload, byte version, uint schemaId, int rows, int columns, long first, long last, bool keyRange,
            bool allowCompression = true)
        {
            byte flags = version == FormatVersion2 && keyRange ? FlagKeyRange : (byte)0;
            ReadOnlySpan<byte> stored = payload;

            if (allowCompression)
            {
                using var compressor = new Compressor(ZstdLevel);
                var compressed = new byte[Compressor.GetCompressBound(payload.Length)];
                int written = compressor.Wrap(payload, compressed);

                if (written < payload.Length)
                {
                    flags |= FlagZstd;
                    stored = compressed.AsSpan(0, written);
                }
            }

            var batch = new byte[HeaderSize + stored.Length];
            var span = batch.AsSpan();

            span[0] = Magic0;
            span[1] = Magic1;
            span[2] = version;
            span[3] = EncoderRevision;
            span[4] = flags;
            // bytes 5..7 are reserved and stay zero
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(8), schemaId);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(12), rows);

            if (version == FormatVersion1)
                span[16] = (byte)columns; // bytes 17..19 are reserved and stay zero
            else
                BinaryPrimitives.WriteUInt16LittleEndian(span.Slice(16), (ushort)columns); // bytes 18..19 are reserved and stay zero

            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(20), payload.Length);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(24), stored.Length);
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(28), first);
            BinaryPrimitives.WriteInt64LittleEndian(span.Slice(36), last);
            stored.CopyTo(span.Slice(HeaderSize));
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(ChecksumOffset), Checksum(batch));

            return batch;
        }

        /// <summary>The verified, decompressed payload of a batch (the column types and streams).</summary>
        internal static byte[] ExtractPayload(ReadOnlySpan<byte> batch)
        {
            var header = ParseHeader(batch);
            var stored = batch.Slice(HeaderSize);

            if (!header.Compressed)
                return stored.ToArray();

            var payload = new byte[header.PayloadLength];
            Decompress(stored, payload);
            return payload;
        }

        /// <summary>CRC-32C over the header bytes before the checksum field and the stored payload (the checksum of sealed chunks).</summary>
        internal static uint Checksum(ReadOnlySpan<byte> batch) =>
            ~Crc32C.Update(Crc32C.Update(uint.MaxValue, batch.Slice(0, ChecksumOffset)), batch.Slice(HeaderSize));


        // === Decoding ===

        private static TableBatchHeader ParseHeader(ReadOnlySpan<byte> batch)
        {
            if (batch.Length < 2 || batch[0] != Magic0 || batch[1] != Magic1)
                throw Error(batch.Length < 2 ? TableBatchFormatError.Truncated : TableBatchFormatError.NotABatch,
                    batch.Length < 2 ? $"{batch.Length} bytes is shorter than the magic" : "the magic bytes do not match");

            if (batch.Length < 3)
                throw Error(TableBatchFormatError.Truncated, "the bytes end before the format version");

            byte version = batch[2];
            if (version != FormatVersion1 && version != FormatVersion2)
                throw Error(TableBatchFormatError.UnknownVersion, $"format version {version} is not supported (this build reads {FormatVersion1} and {FormatVersion2})");

            if (batch.Length < HeaderSize)
                throw Error(TableBatchFormatError.Truncated, $"{batch.Length} bytes is shorter than the {HeaderSize}-byte header");

            int storedLength = BinaryPrimitives.ReadInt32LittleEndian(batch.Slice(24));
            if (storedLength < 1)
                throw Error(TableBatchFormatError.LengthMismatch, $"stored length {storedLength} is not positive");
            if (batch.Length - HeaderSize < storedLength)
                throw Error(TableBatchFormatError.Truncated, $"the header declares {storedLength} stored bytes, {batch.Length - HeaderSize} present");
            if (batch.Length - HeaderSize > storedLength)
                throw Error(TableBatchFormatError.LengthMismatch, $"{batch.Length - HeaderSize - storedLength} bytes after the stored payload");

            uint expected = BinaryPrimitives.ReadUInt32LittleEndian(batch.Slice(ChecksumOffset));
            if (Checksum(batch) != expected)
                throw Error(TableBatchFormatError.ChecksumMismatch, "the CRC-32C over the header and the stored payload does not match");

            byte revision = batch[3];
            byte flags = batch[4];
            uint schemaId = BinaryPrimitives.ReadUInt32LittleEndian(batch.Slice(8));
            int rows = BinaryPrimitives.ReadInt32LittleEndian(batch.Slice(12));
            int payloadLength = BinaryPrimitives.ReadInt32LittleEndian(batch.Slice(20));
            long first = BinaryPrimitives.ReadInt64LittleEndian(batch.Slice(28));
            long last = BinaryPrimitives.ReadInt64LittleEndian(batch.Slice(36));
            int columns;
            bool keyRange;

            if (version == FormatVersion1)
            {
                columns = batch[16];

                if ((flags & ~FlagZstd) != 0)
                    throw Error(TableBatchFormatError.CorruptHeader, $"unknown flags 0x{flags:X2}");
                if (batch[5] != 0 || batch[6] != 0 || batch[7] != 0 || batch[17] != 0 || batch[18] != 0 || batch[19] != 0)
                    throw Error(TableBatchFormatError.CorruptHeader, "reserved header bytes are not zero");
                if (rows < 1 || rows > MaxRows)
                    throw Error(TableBatchFormatError.CorruptHeader, $"row count {rows} outside 1..{MaxRows}");

                keyRange = true;
            }
            else
            {
                columns = BinaryPrimitives.ReadUInt16LittleEndian(batch.Slice(16));

                if ((flags & ~FlagKeyRange) != 0)
                    throw Error(TableBatchFormatError.CorruptHeader, $"unknown flags 0x{flags:X2}");
                if (batch[5] != 0 || batch[6] != 0 || batch[7] != 0 || batch[18] != 0 || batch[19] != 0)
                    throw Error(TableBatchFormatError.CorruptHeader, "reserved header bytes are not zero");
                if (rows < 1 || rows > MaxRowsV2)
                    throw Error(TableBatchFormatError.CorruptHeader, $"row count {rows} outside 1..{MaxRowsV2}");
                if ((long)rows * columns > MaxCellsV2)
                    throw Error(TableBatchFormatError.CorruptHeader, $"{rows} rows x {columns} columns is above {MaxCellsV2} cells");

                keyRange = (flags & FlagKeyRange) != 0;
                if (!keyRange && (first != 0 || last != 0))
                    throw Error(TableBatchFormatError.CorruptHeader, "first and last time are set without a key range");
            }

            if (columns < 1)
                throw Error(TableBatchFormatError.CorruptHeader, "a batch has at least one column");
            if (keyRange && (first > last || (rows == 1 && first != last)))
                throw Error(TableBatchFormatError.CorruptHeader, "first and last time are inconsistent");

            int maxPayload = MaxPayloadOf(version, rows, columns);
            if (payloadLength < columns || payloadLength > maxPayload)
                throw Error(TableBatchFormatError.LengthMismatch, $"payload length {payloadLength} outside {columns}..{maxPayload} for {rows} rows and {columns} columns");

            bool compressed = (flags & FlagZstd) != 0;
            if (!compressed && payloadLength != storedLength)
                throw Error(TableBatchFormatError.LengthMismatch, $"an uncompressed payload of {payloadLength} bytes is stored as {storedLength}");
            if (compressed)
                ValidateZstdFrame(batch.Slice(HeaderSize), payloadLength);

            return new TableBatchHeader(version, revision, schemaId, rows, columns, first, last, compressed, payloadLength, storedLength, keyRange);
        }

        // One zstd frame (not a skippable one) that declares exactly the payload length and spans every stored byte;
        // checked before anything is allocated for the decompression.
        private static unsafe void ValidateZstdFrame(ReadOnlySpan<byte> stored, int payloadLength)
        {
            if (stored.Length < 4 || BinaryPrimitives.ReadUInt32LittleEndian(stored) != ZstdFrameMagic)
                throw Error(TableBatchFormatError.CorruptFrame, "the stored payload does not start with a zstd frame");

            fixed (byte* source = stored)
            {
                ulong contentSize = ZstdSharp.Unsafe.Methods.ZSTD_getFrameContentSize(source, (nuint)stored.Length);
                if (contentSize != (ulong)payloadLength)
                    throw Error(TableBatchFormatError.CorruptFrame, $"the zstd frame does not declare a content size of {payloadLength} bytes");

                nuint frameSize = ZstdSharp.Unsafe.Methods.ZSTD_findFrameCompressedSize(source, (nuint)stored.Length);
                if (ZstdSharp.Unsafe.Methods.ZSTD_isError(frameSize) || frameSize != (nuint)stored.Length)
                    throw Error(TableBatchFormatError.CorruptFrame, "the stored payload is not exactly one zstd frame");
            }
        }

        private static ReadOnlySpan<byte> Decompress(ReadOnlySpan<byte> stored, Span<byte> destination)
        {
            int written;

            try
            {
                using var decompressor = new Decompressor();
                written = decompressor.Unwrap(stored, destination);
            }
            catch (ZstdException ex)
            {
                throw Error(TableBatchFormatError.CorruptFrame, "the zstd payload does not decompress: " + ex.Message, ex);
            }

            if (written != destination.Length)
                throw Error(TableBatchFormatError.LengthMismatch, $"the zstd payload decompressed to {written} bytes, the header declares {destination.Length}");

            return destination;
        }

        private static TableBatch ReadPayload(ReadOnlySpan<byte> payload, TableBatchHeader header)
        {
            int rows = header.RowCount;
            int count = header.ColumnCount;
            bool v1 = header.FormatVersion == FormatVersion1;
            var reader = new ByteReader(payload);
            var types = new TableColumnType[count];
            var columns = new TableBatchColumn[count];
            var lastType = v1 ? TableColumnType.Double : TableColumnType.String;

            try
            {
                for (int c = 0; c < count; c++)
                {
                    byte type = reader.ReadByte();
                    if (type < (byte)TableColumnType.Time || type > (byte)lastType)
                        throw Error(TableBatchFormatError.CorruptStream, $"column {c} has the unknown type {type}");
                    types[c] = (TableColumnType)type;
                }

                int firstWithPresence = 0;

                if (v1)
                {
                    if (types[0] != TableColumnType.Time)
                        throw Error(TableBatchFormatError.CorruptStream, $"the first column is {types[0]}, not the time");

                    var time = new long[rows];
                    ReadIntStream(ref reader, time, 0);
                    columns[0] = TableBatchColumn.Time(time);
                    firstWithPresence = 1;
                }

                var present = new bool[rows];

                for (int c = firstWithPresence; c < count; c++)
                {
                    int n = Presence.Read(ref reader, present);
                    byte[] nullMap = null;

                    if (n < rows)
                    {
                        nullMap = new byte[TableNullMap.ByteLength(rows)];
                        for (int r = 0; r < rows; r++)
                            if (!present[r])
                                TableNullMap.SetNull(nullMap, r);
                    }

                    switch (types[c])
                    {
                        case TableColumnType.Double:
                            {
                                var values = new double[rows];
                                if (n > 0)
                                {
                                    var bits = new ulong[n];
                                    ReadDoubleStream(ref reader, bits, c);
                                    for (int r = 0, i = 0; r < rows; r++)
                                        if (present[r])
                                            values[r] = BitConverter.Int64BitsToDouble((long)bits[i++]);
                                }
                                columns[c] = new TableBatchColumn(TableColumnType.Double, null, values, nullMap);
                                break;
                            }

                        case TableColumnType.String:
                            {
                                var values = new string[rows];
                                if (n > 0)
                                {
                                    byte encoding = reader.ReadByte();
                                    if (encoding != EncodingString)
                                        throw Error(TableBatchFormatError.CorruptStream, $"column {c}: encoding {encoding} is not one of a string column");

                                    var compact = new string[n];
                                    StringColumn.Read(ref reader, compact);
                                    for (int r = 0, i = 0; r < rows; r++)
                                        if (present[r])
                                            values[r] = compact[i++];
                                }
                                columns[c] = new TableBatchColumn(values, nullMap);
                                break;
                            }

                        default:
                            {
                                var values = new long[rows];
                                if (n > 0)
                                {
                                    var compact = new long[n];
                                    ReadIntStream(ref reader, compact, c);
                                    for (int r = 0, i = 0; r < rows; r++)
                                        if (present[r])
                                            values[r] = compact[i++];
                                }
                                columns[c] = new TableBatchColumn(types[c], values, null, nullMap);
                                break;
                            }
                    }
                }

                if (reader.Remaining != 0)
                    throw Error(TableBatchFormatError.LengthMismatch, $"{reader.Remaining} bytes after the last column");
            }
            catch (Exception ex) when (ex is not TableBatchFormatException and not OutOfMemoryException)
            {
                // A coder's refusal (ChunkFormatException) or anything else a damaged stream provokes.
                throw Error(TableBatchFormatError.CorruptStream, ex.Message, ex);
            }

            bool keyRange = v1 || HasKeyRange(columns[0]);

            if (keyRange != header.HasKeyRange)
                throw Error(TableBatchFormatError.HeaderMismatch, keyRange
                    ? "the first column is a time or int64 column without nulls, but the header has no key range"
                    : "the header has a key range, but the first column is not a time or int64 column without nulls");

            if (keyRange)
            {
                var (first, last) = MinMax(columns[0].Int64Values);
                if (first != header.FirstTime || last != header.LastTime)
                    throw Error(TableBatchFormatError.HeaderMismatch, "the first column does not have the header's first and last time");
            }

            return new TableBatch(header.SchemaId, columns);
        }

        private static void ReadIntStream(ref ByteReader reader, Span<long> destination, int column)
        {
            byte encoding = reader.ReadByte();

            switch (encoding)
            {
                case EncodingRaw:
                    if (reader.Remaining < destination.Length * 8L)
                        throw Error(TableBatchFormatError.CorruptStream, $"column {column}: the raw stream is cut short");
                    for (int i = 0; i < destination.Length; i++)
                        destination[i] = (long)reader.ReadUInt64();
                    break;

                case EncodingInt:
                    IntColumn.Read(ref reader, destination);
                    break;

                default:
                    throw Error(TableBatchFormatError.CorruptStream, $"column {column}: encoding {encoding} is not one of an integer column");
            }
        }

        internal static void ReadDoubleStream(ref ByteReader reader, Span<ulong> destination, int column)
        {
            int n = destination.Length;
            ulong exceptionCount = reader.ReadVarUInt();

            if (exceptionCount > (ulong)MaxExceptions(n) || exceptionCount >= (ulong)n)
                throw Error(TableBatchFormatError.CountMismatch, $"column {column}: {exceptionCount} exceptions in a column of {n} values (at most {Math.Min(MaxExceptions(n), n - 1)})");

            int exceptions = (int)exceptionCount;
            Span<int> indices = exceptions <= 64 ? stackalloc int[exceptions] : new int[exceptions];
            Span<ulong> values = exceptions <= 64 ? stackalloc ulong[exceptions] : new ulong[exceptions];
            long index = 0;

            for (int e = 0; e < exceptions; e++)
            {
                ulong delta = reader.ReadVarUInt();
                if (e > 0 && delta == 0)
                    throw Error(TableBatchFormatError.CountMismatch, $"column {column}: the exceptions are not in ascending order");

                index += (long)Math.Min(delta, (ulong)int.MaxValue);
                if (index >= n)
                    throw Error(TableBatchFormatError.CountMismatch, $"column {column}: exception at value {index} of {n}");

                indices[e] = (int)index;
                values[e] = reader.ReadUInt64();
            }

            byte encoding = reader.ReadByte();

            switch (encoding)
            {
                case EncodingRaw:
                    if (exceptions > 0)
                        throw Error(TableBatchFormatError.CountMismatch, $"column {column}: exceptions beside a raw stream");
                    if (reader.Remaining < n * 8L)
                        throw Error(TableBatchFormatError.CorruptStream, $"column {column}: the raw stream is cut short");
                    for (int i = 0; i < n; i++)
                        destination[i] = reader.ReadUInt64();
                    return;

                case EncodingDouble:
                    var clean = new ulong[n - exceptions];
                    DoubleColumn.Read(ref reader, clean);
                    for (int i = 0, e = 0, o = 0; i < n; i++)
                        destination[i] = e < exceptions && indices[e] == i ? values[e++] : clean[o++];
                    return;

                default:
                    throw Error(TableBatchFormatError.CorruptStream, $"column {column}: encoding {encoding} is not one of a double column");
            }
        }

        private static TableBatchFormatException Error(TableBatchFormatError error, string message, Exception inner = null) => new(error, message, inner);
    }
}
