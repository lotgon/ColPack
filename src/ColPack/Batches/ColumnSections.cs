using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using ColPack.Format;
using ZstdSharp;

namespace ColPack.Batches
{
    /// <summary>
    /// The payload of batch format 2: every column in a section of its own, compressed alone, so that a column costs
    /// what its own statistics allow and a reader decodes only the columns it asks for.
    /// <code>
    /// types       column count bytes (1 time, 2 int64, 3 double, 4 string)
    /// directory   column count varints: the stored length of each section (at least 1)
    /// sections    in column order; a section is a mode byte, then
    ///               0: the content as it is
    ///               1: one zstd frame that declares the content's length
    /// content     the presence, then (when a row is present) the stream of the present values:
    ///               time and int64:  0 raw | 1 integer coder | 4 scaled: varint g ≥ 2, then an integer coder stream of value / g
    ///               double:          the exception list and 0 raw | 2 double coder, as in format 1
    ///               string:          3, then a string coder stream
    /// </code>
    /// The encoder writes, per column, the candidate stream that is smallest after zstd at <see cref="TableBatchCodec.ZstdLevel"/>.
    /// </summary>
    internal static class ColumnSections
    {
        internal const byte SectionStored = 0;
        internal const byte SectionZstd = 1;

        internal const byte EncodingScaled = 4;

        private const uint ZstdFrameMagic = 0xFD2FB528;


        /// <summary>The largest content of one column section of <paramref name="rows"/> rows.</summary>
        public static long MaxContentLength(TableColumnType type, int rows) =>
            rows * 16L + 1024 + (type == TableColumnType.String ? TableBatchCodec.StringAllowanceV2 : 0);


        // === Encoding ===

        public static void Write(ByteSink payload, TableBatch batch, TableBatchEncodeStats stats)
        {
            int columns = batch.Columns.Count;
            int rows = batch.RowCount;
            var sections = new byte[columns][];

            using var compressor = new Compressor(TableBatchCodec.ZstdLevel);

            for (int c = 0; c < columns; c++)
                sections[c] = Section(batch.Columns[c], rows, compressor, stats, time: c == 0 && batch.Columns[c].Type == TableColumnType.Time);

            for (int c = 0; c < columns; c++)
                payload.WriteByte((byte)batch.Columns[c].Type);
            for (int c = 0; c < columns; c++)
                payload.WriteVarUInt((ulong)sections[c].Length);
            for (int c = 0; c < columns; c++)
                payload.WriteBytes(sections[c]);
        }

        private static byte[] Section(TableBatchColumn column, int rows, Compressor compressor, TableBatchEncodeStats stats, bool time)
        {
            var present = new bool[rows];
            int count = 0;

            for (int r = 0; r < rows; r++)
            {
                present[r] = !column.IsNull(r);
                if (present[r])
                    count++;
            }

            if (stats is not null)
                stats.NullCells += rows - count;

            var presence = new ByteSink(rows / 8 + 8);
            Presence.Write(presence, present);

            var candidates = new List<(ByteSink Stream, string Kind)>();

            if (count > 0)
            {
                switch (column.Type)
                {
                    case TableColumnType.Double:
                        DoubleCandidates(column, present, count, candidates, stats);
                        break;

                    case TableColumnType.String:
                        {
                            var values = new string[count];
                            for (int r = 0, i = 0; r < rows; r++)
                                if (present[r])
                                    values[i++] = column.StringValues[r];

                            var stream = new ByteSink();
                            stream.WriteByte(TableBatchCodec.EncodingString);
                            StringColumn.Write(stream, values);
                            candidates.Add((stream, "string"));
                            break;
                        }

                    default:
                        {
                            var values = new long[count];
                            for (int r = 0, i = 0; r < rows; r++)
                                if (present[r])
                                    values[i++] = column.Int64Values[r];

                            IntCandidates(values, candidates);
                            break;
                        }
                }
            }
            else
            {
                candidates.Add((new ByteSink(1), "none"));
            }

            // The smallest section among the candidates, each stored or compressed, whichever is smaller.
            byte[] best = null;
            string bestKind = null;

            foreach (var (stream, kind) in candidates)
            {
                var content = new byte[presence.Length + stream.Length];
                presence.Written.CopyTo(content);
                stream.Written.CopyTo(content.AsSpan(presence.Length));

                var section = Wrap(content, compressor);
                if (best is null || section.Length < best.Length)
                {
                    best = section;
                    bestKind = kind;
                }
            }

            if (stats is not null)
                Count(stats, bestKind, column.Type, time);

            return best;
        }

        private static byte[] Wrap(byte[] content, Compressor compressor)
        {
            var compressed = new byte[Compressor.GetCompressBound(content.Length) + 1];
            int written = compressor.Wrap(content, compressed.AsSpan(1));

            if (written < content.Length)
            {
                compressed[0] = SectionZstd;
                return compressed.AsSpan(0, written + 1).ToArray();
            }

            var stored = new byte[content.Length + 1];
            stored[0] = SectionStored;
            content.CopyTo(stored, 1);
            return stored;
        }

        private static void IntCandidates(long[] values, List<(ByteSink, string)> candidates)
        {
            if (IntColumn.IsConstant(values))
            {
                var constant = new ByteSink(16);
                constant.WriteByte(TableBatchCodec.EncodingInt);
                IntColumn.Write(constant, values);
                candidates.Add((constant, "constant"));
                return;
            }

            for (int order = IntColumn.OrderRaw; order <= IntColumn.OrderDeltaOfDelta; order++)
            {
                var stream = new ByteSink(values.Length * 3 + 16);
                stream.WriteByte(TableBatchCodec.EncodingInt);
                IntColumn.WriteVarint(stream, values, order);
                candidates.Add((stream, "int"));
            }

            ulong gcd = Gcd(values);
            if (gcd > 1)
            {
                var scaled = new long[values.Length];
                for (int i = 0; i < values.Length; i++)
                    scaled[i] = values[i] / (long)gcd;

                for (int order = IntColumn.OrderRaw; order <= IntColumn.OrderDeltaOfDelta; order++)
                {
                    var stream = new ByteSink(values.Length * 3 + 16);
                    stream.WriteByte(EncodingScaled);
                    stream.WriteVarUInt(gcd);
                    IntColumn.WriteVarint(stream, scaled, order);
                    candidates.Add((stream, "scaled"));
                }
            }

            var raw = new ByteSink(values.Length * 8 + 1);
            raw.WriteByte(TableBatchCodec.EncodingRaw);
            foreach (var v in values)
                raw.WriteUInt64((ulong)v);
            candidates.Add((raw, "raw"));
        }

        // The greatest common divisor of the magnitudes; 1 when a value is long.MinValue (no magnitude) or all are zero.
        internal static ulong Gcd(long[] values)
        {
            ulong g = 0;
            foreach (var v in values)
            {
                if (v == long.MinValue)
                    return 1;

                ulong a = (ulong)Math.Abs(v), b = g;
                while (b != 0)
                {
                    ulong t = a % b;
                    a = b;
                    b = t;
                }
                g = a;

                if (g == 1)
                    return 1;
            }
            return g == 0 ? 1 : g;
        }

        private static void DoubleCandidates(TableBatchColumn column, bool[] present, int count, List<(ByteSink, string)> candidates, TableBatchEncodeStats stats)
        {
            var bits = new ulong[count];
            for (int r = 0, i = 0; r < present.Length; r++)
                if (present[r])
                    bits[i++] = (ulong)BitConverter.DoubleToInt64Bits(column.DoubleValues[r]);

            // The rule of format 1 (decimal mode with exceptions, or the double coder's own choice), then raw.
            var rule = new ByteSink(count * 3 + 16);
            TableBatchCodec.WriteDoubleRule(rule, bits, stats);
            candidates.Add((rule, "double"));

            var raw = new ByteSink(count * 8 + 2);
            raw.WriteVarUInt(0);
            raw.WriteByte(TableBatchCodec.EncodingRaw);
            foreach (var b in bits)
                raw.WriteUInt64(b);
            candidates.Add((raw, "raw"));
        }

        private static void Count(TableBatchEncodeStats stats, string kind, TableColumnType type, bool time)
        {
            switch (type)
            {
                case TableColumnType.Double:
                    if (kind == "raw") stats.DoubleRaw++; else stats.DoubleCoded++;
                    break;
                case TableColumnType.String:
                    stats.StringCoded++;
                    break;
                default:
                    if (kind == "scaled") stats.ScaledColumns++;
                    if (time) { if (kind == "raw") stats.TimeRaw++; else stats.TimeCoded++; }
                    else { if (kind == "raw") stats.Int64Raw++; else stats.Int64Coded++; }
                    break;
            }
        }


        // === Decoding ===

        /// <summary>
        /// Reads the columns of a payload of format 2. Only the columns whose <paramref name="wanted"/> entry is true
        /// (every column when null) are decoded; the others are skipped and returned as null. Throws
        /// <see cref="TableBatchFormatException"/>; never returns a partial column.
        /// </summary>
        public static TableBatchColumn[] Read(ReadOnlySpan<byte> payload, int rows, int columnCount, bool[] wanted)
        {
            var reader = new ByteReader(payload);
            var types = new TableColumnType[columnCount];
            var lengths = new int[columnCount];
            var result = new TableBatchColumn[columnCount];

            try
            {
                for (int c = 0; c < columnCount; c++)
                {
                    byte type = reader.ReadByte();
                    if (type < (byte)TableColumnType.Time || type > (byte)TableColumnType.String)
                        throw Error(TableBatchFormatError.CorruptStream, $"column {c} has the unknown type {type}");
                    types[c] = (TableColumnType)type;
                }

                long total = 0;
                for (int c = 0; c < columnCount; c++)
                {
                    ulong length = reader.ReadVarUInt();
                    if (length < 1 || length > (ulong)reader.Remaining)
                        throw Error(TableBatchFormatError.LengthMismatch, $"column {c}: a section of {length} bytes in a payload of {payload.Length}");
                    lengths[c] = (int)length;
                    total += (long)length;
                }

                if (total != reader.Remaining)
                    throw Error(TableBatchFormatError.LengthMismatch, $"the sections hold {total} bytes, the payload {reader.Remaining} after the directory");
            }
            catch (ChunkFormatException ex)
            {
                throw Error(TableBatchFormatError.CorruptStream, ex.Message, ex);
            }

            int offset = payload.Length - reader.Remaining;

            for (int c = 0; c < columnCount; c++)
            {
                var section = payload.Slice(offset, lengths[c]);
                offset += lengths[c];

                if (wanted is not null && !wanted[c])
                    continue;

                result[c] = ReadSection(section, types[c], rows, c);
            }

            return result;
        }

        private static TableBatchColumn ReadSection(ReadOnlySpan<byte> section, TableColumnType type, int rows, int column)
        {
            long maxContent = MaxContentLength(type, rows);
            byte mode = section[0];
            var body = section.Slice(1);
            byte[] rented = null;

            try
            {
                ReadOnlySpan<byte> content;

                switch (mode)
                {
                    case SectionStored:
                        if (body.Length > maxContent)
                            throw Error(TableBatchFormatError.LengthMismatch, $"column {column}: {body.Length} bytes of content, at most {maxContent}");
                        content = body;
                        break;

                    case SectionZstd:
                        {
                            int length = FrameContentLength(body, maxContent, column);
                            rented = ArrayPool<byte>.Shared.Rent(length);
                            int written;
                            try
                            {
                                using var decompressor = new Decompressor();
                                written = decompressor.Unwrap(body, rented.AsSpan(0, length));
                            }
                            catch (ZstdException ex)
                            {
                                throw Error(TableBatchFormatError.CorruptFrame, $"column {column}: the zstd frame does not decompress: {ex.Message}", ex);
                            }
                            if (written != length)
                                throw Error(TableBatchFormatError.LengthMismatch, $"column {column}: the zstd frame decompressed to {written} bytes, it declares {length}");
                            content = rented.AsSpan(0, length);
                            break;
                        }

                    default:
                        throw Error(TableBatchFormatError.CorruptStream, $"column {column}: unknown section mode {mode}");
                }

                return ReadContent(content, type, rows, column);
            }
            finally
            {
                if (rented is not null)
                    ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private static unsafe int FrameContentLength(ReadOnlySpan<byte> frame, long maxContent, int column)
        {
            if (frame.Length < 4 || BinaryPrimitives.ReadUInt32LittleEndian(frame) != ZstdFrameMagic)
                throw Error(TableBatchFormatError.CorruptFrame, $"column {column}: the section does not hold a zstd frame");

            fixed (byte* source = frame)
            {
                ulong contentSize = ZstdSharp.Unsafe.Methods.ZSTD_getFrameContentSize(source, (nuint)frame.Length);
                if (contentSize == 0 || contentSize > (ulong)maxContent)
                    throw Error(TableBatchFormatError.CorruptFrame, $"column {column}: the zstd frame does not declare a content size within 1..{maxContent}");

                nuint frameSize = ZstdSharp.Unsafe.Methods.ZSTD_findFrameCompressedSize(source, (nuint)frame.Length);
                if (ZstdSharp.Unsafe.Methods.ZSTD_isError(frameSize) || frameSize != (nuint)frame.Length)
                    throw Error(TableBatchFormatError.CorruptFrame, $"column {column}: the section is not exactly one zstd frame");

                return (int)contentSize;
            }
        }

        private static TableBatchColumn ReadContent(ReadOnlySpan<byte> content, TableColumnType type, int rows, int column)
        {
            var reader = new ByteReader(content);

            try
            {
                var present = new bool[rows];
                int n = Presence.Read(ref reader, present);
                byte[] nullMap = null;

                if (n < rows)
                {
                    nullMap = new byte[TableNullMap.ByteLength(rows)];
                    for (int r = 0; r < rows; r++)
                        if (!present[r])
                            TableNullMap.SetNull(nullMap, r);
                }

                TableBatchColumn result;

                switch (type)
                {
                    case TableColumnType.Double:
                        {
                            var values = new double[rows];
                            if (n > 0)
                            {
                                var bits = new ulong[n];
                                TableBatchCodec.ReadDoubleStream(ref reader, bits, column);
                                for (int r = 0, i = 0; r < rows; r++)
                                    if (present[r])
                                        values[r] = BitConverter.Int64BitsToDouble((long)bits[i++]);
                            }
                            result = TableBatchColumn.Double(values, nullMap);
                            break;
                        }

                    case TableColumnType.String:
                        {
                            var values = new string[rows];
                            if (n > 0)
                            {
                                byte encoding = reader.ReadByte();
                                if (encoding != TableBatchCodec.EncodingString)
                                    throw Error(TableBatchFormatError.CorruptStream, $"column {column}: encoding {encoding} is not one of a string column");
                                var compact = new string[n];
                                StringColumn.Read(ref reader, compact);
                                for (int r = 0, i = 0; r < rows; r++)
                                    if (present[r])
                                        values[r] = compact[i++];
                            }
                            result = TableBatchColumn.String(values, nullMap);
                            break;
                        }

                    default:
                        {
                            var values = new long[rows];
                            if (n > 0)
                            {
                                var compact = new long[n];
                                ReadIntStream(ref reader, compact, column);
                                if (n == rows)
                                {
                                    values = compact;
                                }
                                else
                                {
                                    for (int r = 0, i = 0; r < rows; r++)
                                        if (present[r])
                                            values[r] = compact[i++];
                                }
                            }
                            result = new TableBatchColumn(type, values, null, nullMap);
                            break;
                        }
                }

                if (reader.Remaining != 0)
                    throw Error(TableBatchFormatError.LengthMismatch, $"column {column}: {reader.Remaining} bytes after the stream");

                return result;
            }
            catch (Exception ex) when (ex is not TableBatchFormatException and not OutOfMemoryException)
            {
                throw Error(TableBatchFormatError.CorruptStream, $"column {column}: {ex.Message}", ex);
            }
        }

        private static void ReadIntStream(ref ByteReader reader, Span<long> destination, int column)
        {
            byte encoding = reader.ReadByte();

            switch (encoding)
            {
                case TableBatchCodec.EncodingRaw:
                    if (reader.Remaining < destination.Length * 8L)
                        throw Error(TableBatchFormatError.CorruptStream, $"column {column}: the raw stream is cut short");
                    for (int i = 0; i < destination.Length; i++)
                        destination[i] = (long)reader.ReadUInt64();
                    return;

                case TableBatchCodec.EncodingInt:
                    IntColumn.Read(ref reader, destination);
                    return;

                case EncodingScaled:
                    {
                        ulong g = reader.ReadVarUInt();
                        if (g < 2 || g > long.MaxValue)
                            throw Error(TableBatchFormatError.CorruptStream, $"column {column}: scale {g} outside 2..{long.MaxValue}");
                        IntColumn.Read(ref reader, destination);
                        long scale = (long)g;
                        for (int i = 0; i < destination.Length; i++)
                        {
                            long v = destination[i];
                            // Only values whose product fits: the encoder never writes another.
                            if (v > long.MaxValue / scale || v < long.MinValue / scale)
                                throw Error(TableBatchFormatError.CorruptStream, $"column {column}: a scaled value overflows");
                            destination[i] = v * scale;
                        }
                        return;
                    }

                default:
                    throw Error(TableBatchFormatError.CorruptStream, $"column {column}: encoding {encoding} is not one of an integer column");
            }
        }

        private static TableBatchFormatException Error(TableBatchFormatError error, string message, Exception inner = null) => new(error, message, inner);
    }
}
