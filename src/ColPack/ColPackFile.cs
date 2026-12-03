using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ColPack.Batches;
using ColPack.Format;

namespace ColPack
{
    /// <summary>
    /// The layout of a ColPack file (container version 1), specified in <c>docs/file-format.md</c>:
    /// <code>
    /// header   magic "COLPACK\x1A", version u16, flags u16, body length u32, body (schema, metadata), CRC-32C
    /// batch*   TableBatchCodec batches, each with its own header and CRC-32C
    /// trailer  the index (one fixed entry per batch) and the trailer metadata
    /// footer   trailer offset u64, trailer length u32, trailer CRC-32C, row count u64, magic "\x1AKCAPLOC"
    /// </code>
    /// The file is written front to back (a pipe will do); it is read from the footer, so a reader finds any batch by
    /// its key range without reading the others.
    /// </summary>
    public static class ColPackFile
    {
        public const string Extension = ".colpack";

        public const ushort ContainerVersion = 1;

        public const int HeaderPrefixSize = 16;

        public const int FooterSize = 32;

        public const int IndexEntrySize = 36;

        /// <summary>The largest header body or trailer a reader accepts (64 MiB).</summary>
        public const int MaxSectionLength = 64 << 20;

        internal static readonly byte[] HeaderMagic = { (byte)'C', (byte)'O', (byte)'L', (byte)'P', (byte)'A', (byte)'C', (byte)'K', 0x1A };

        internal static readonly byte[] FooterMagic = { 0x1A, (byte)'K', (byte)'C', (byte)'A', (byte)'P', (byte)'L', (byte)'O', (byte)'C' };

        internal static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

        /// <summary>True when the bytes start with the ColPack magic.</summary>
        public static bool HasMagic(ReadOnlySpan<byte> start) => start.Length >= 8 && start.Slice(0, 8).SequenceEqual(HeaderMagic);


        // === Header ===

        internal static byte[] WriteHeader(ColPackSchema schema)
        {
            var body = new ByteSink();
            body.WriteVarUInt((ulong)schema.Columns.Count);

            foreach (var column in schema.Columns)
            {
                WriteString(body, column.Name);
                body.WriteByte((byte)column.Type);
                WriteString(body, column.Unit);
                WriteString(body, column.TextFormat);
            }

            WriteMap(body, schema.Metadata);

            var header = new byte[HeaderPrefixSize + body.Length + 4];
            HeaderMagic.CopyTo(header, 0);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(8), ContainerVersion);
            BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(10), 0);
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), body.Length);
            body.Written.CopyTo(header.AsSpan(HeaderPrefixSize));
            BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(HeaderPrefixSize + body.Length), Crc(header.AsSpan(0, HeaderPrefixSize + body.Length)));
            return header;
        }

        /// <summary>Reads the header from the start of <paramref name="stream"/>; returns the schema and the header's length.</summary>
        internal static (ColPackSchema Schema, int Length) ReadHeader(Stream stream)
        {
            var prefix = new byte[HeaderPrefixSize];
            ReadExactly(stream, prefix, "the header");

            if (!HasMagic(prefix))
                throw Error(ColPackFormatError.NotAColPackFile, "the file does not start with the ColPack magic");

            ushort version = BinaryPrimitives.ReadUInt16LittleEndian(prefix.AsSpan(8));
            if (version != ContainerVersion)
                throw Error(ColPackFormatError.UnknownVersion, $"container version {version} is not supported (this build reads {ContainerVersion})");

            if (BinaryPrimitives.ReadUInt16LittleEndian(prefix.AsSpan(10)) != 0)
                throw Error(ColPackFormatError.CorruptHeader, "unknown header flags");

            int bodyLength = BinaryPrimitives.ReadInt32LittleEndian(prefix.AsSpan(12));
            if (bodyLength < 1 || bodyLength > MaxSectionLength)
                throw Error(ColPackFormatError.CorruptHeader, $"header body length {bodyLength} outside 1..{MaxSectionLength}");

            var header = new byte[HeaderPrefixSize + bodyLength + 4];
            prefix.CopyTo(header, 0);
            ReadExactly(stream, header.AsSpan(HeaderPrefixSize), "the header");

            uint expected = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(HeaderPrefixSize + bodyLength));
            if (Crc(header.AsSpan(0, HeaderPrefixSize + bodyLength)) != expected)
                throw Error(ColPackFormatError.ChecksumMismatch, "the CRC-32C of the header does not match");

            try
            {
                var reader = new ByteReader(header.AsSpan(HeaderPrefixSize, bodyLength));
                int count = reader.ReadCount(TableBatchCodec.MaxColumnsV2);
                if (count < 1)
                    throw Error(ColPackFormatError.CorruptHeader, "a schema has at least one column");

                var columns = new ColumnSpec[count];
                for (int c = 0; c < count; c++)
                {
                    string name = ReadString(ref reader);
                    byte type = reader.ReadByte();
                    if (type < (byte)TableColumnType.Time || type > (byte)TableColumnType.String)
                        throw Error(ColPackFormatError.CorruptHeader, $"column {c} has the unknown type {type}");
                    columns[c] = new ColumnSpec(name, (TableColumnType)type, ReadString(ref reader), ReadString(ref reader));
                }

                var metadata = ReadMap(ref reader);

                if (reader.Remaining != 0)
                    throw Error(ColPackFormatError.CorruptHeader, $"{reader.Remaining} bytes after the header body");

                return (new ColPackSchema(columns, metadata), header.Length);
            }
            catch (Exception ex) when (ex is not ColPackFormatException and not OutOfMemoryException)
            {
                throw Error(ColPackFormatError.CorruptHeader, ex.Message, ex);
            }
        }


        // === Trailer and footer ===

        internal static byte[] WriteTrailer(IReadOnlyList<BatchIndexEntry> index, IReadOnlyDictionary<string, string> metadata, long rows)
        {
            var trailer = new ByteSink(index.Count * IndexEntrySize + 256);
            trailer.WriteVarUInt((ulong)index.Count);

            Span<byte> entry = stackalloc byte[IndexEntrySize];
            foreach (var e in index)
            {
                entry.Clear();
                BinaryPrimitives.WriteInt64LittleEndian(entry, e.Offset);
                BinaryPrimitives.WriteInt32LittleEndian(entry.Slice(8), e.Length);
                BinaryPrimitives.WriteInt32LittleEndian(entry.Slice(12), e.Rows);
                entry[16] = e.HasKeyRange ? (byte)1 : (byte)0;
                BinaryPrimitives.WriteInt64LittleEndian(entry.Slice(20), e.FirstKey);
                BinaryPrimitives.WriteInt64LittleEndian(entry.Slice(28), e.LastKey);
                trailer.WriteBytes(entry);
            }

            WriteMap(trailer, metadata);

            var bytes = trailer.Written.ToArray();
            return bytes;
        }

        internal static byte[] WriteFooter(long trailerOffset, ReadOnlySpan<byte> trailer, long rows)
        {
            var footer = new byte[FooterSize];
            BinaryPrimitives.WriteInt64LittleEndian(footer.AsSpan(0), trailerOffset);
            BinaryPrimitives.WriteInt32LittleEndian(footer.AsSpan(8), trailer.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(footer.AsSpan(12), Crc(trailer));
            BinaryPrimitives.WriteInt64LittleEndian(footer.AsSpan(16), rows);
            FooterMagic.CopyTo(footer, 24);
            return footer;
        }

        /// <summary>Reads the footer and the trailer of a seekable stream whose header ends at <paramref name="dataStart"/>.</summary>
        internal static (BatchIndexEntry[] Index, Dictionary<string, string> Metadata, long Rows) ReadTrailer(Stream stream, long dataStart)
        {
            long length = stream.Length;
            if (length < dataStart + FooterSize)
                throw Error(ColPackFormatError.Truncated, "the file ends before its footer: it was not completed");

            var footer = new byte[FooterSize];
            stream.Position = length - FooterSize;
            ReadExactly(stream, footer, "the footer");

            if (!footer.AsSpan(24).SequenceEqual(FooterMagic))
                throw Error(ColPackFormatError.Truncated, "the file does not end with the ColPack footer: it was cut or not completed");

            long trailerOffset = BinaryPrimitives.ReadInt64LittleEndian(footer.AsSpan(0));
            int trailerLength = BinaryPrimitives.ReadInt32LittleEndian(footer.AsSpan(8));
            uint expected = BinaryPrimitives.ReadUInt32LittleEndian(footer.AsSpan(12));
            long rows = BinaryPrimitives.ReadInt64LittleEndian(footer.AsSpan(16));

            if (trailerLength < 1 || trailerLength > MaxSectionLength || trailerOffset < dataStart || trailerOffset + trailerLength != length - FooterSize)
                throw Error(ColPackFormatError.CorruptIndex, "the footer's trailer offset and length do not fit the file");

            var trailer = new byte[trailerLength];
            stream.Position = trailerOffset;
            ReadExactly(stream, trailer, "the trailer");

            if (Crc(trailer) != expected)
                throw Error(ColPackFormatError.ChecksumMismatch, "the CRC-32C of the index does not match");

            try
            {
                var reader = new ByteReader(trailer);
                int count = reader.ReadCount(trailerLength / IndexEntrySize);
                var index = new BatchIndexEntry[count];
                long expectedOffset = dataStart, total = 0;

                for (int i = 0; i < count; i++)
                {
                    var e = reader.ReadBytes(IndexEntrySize);
                    long offset = BinaryPrimitives.ReadInt64LittleEndian(e);
                    int len = BinaryPrimitives.ReadInt32LittleEndian(e.Slice(8));
                    int batchRows = BinaryPrimitives.ReadInt32LittleEndian(e.Slice(12));
                    byte flags = e[16];
                    long first = BinaryPrimitives.ReadInt64LittleEndian(e.Slice(20));
                    long last = BinaryPrimitives.ReadInt64LittleEndian(e.Slice(28));

                    if (offset != expectedOffset || len < TableBatchCodec.HeaderSize || offset + len > trailerOffset)
                        throw Error(ColPackFormatError.CorruptIndex, $"batch {i}: offset {offset} and length {len} do not follow the previous batch");
                    if (batchRows < 1 || batchRows > TableBatchCodec.MaxRowsV2 || flags > 1 || e[17] != 0 || e[18] != 0 || e[19] != 0)
                        throw Error(ColPackFormatError.CorruptIndex, $"batch {i}: a bad row count or flags");
                    if (flags == 1 ? first > last : first != 0 || last != 0)
                        throw Error(ColPackFormatError.CorruptIndex, $"batch {i}: a bad key range");

                    index[i] = new BatchIndexEntry(offset, len, batchRows, flags == 1, first, last);
                    expectedOffset = offset + len;
                    total += batchRows;
                }

                if (expectedOffset != trailerOffset)
                    throw Error(ColPackFormatError.CorruptIndex, "the batches do not end where the trailer starts");
                if (total != rows)
                    throw Error(ColPackFormatError.CorruptIndex, $"the footer says {rows} rows, the index {total}");

                var metadata = ReadMap(ref reader);
                if (reader.Remaining != 0)
                    throw Error(ColPackFormatError.CorruptIndex, $"{reader.Remaining} bytes after the trailer metadata");

                return (index, metadata, rows);
            }
            catch (Exception ex) when (ex is not ColPackFormatException and not OutOfMemoryException)
            {
                throw Error(ColPackFormatError.CorruptIndex, ex.Message, ex);
            }
        }


        // === Helpers ===

        internal static uint Crc(ReadOnlySpan<byte> data) => ~Crc32C.Update(uint.MaxValue, data);

        private static void WriteString(ByteSink sink, string value)
        {
            var bytes = Utf8.GetBytes(value);
            sink.WriteVarUInt((ulong)bytes.Length);
            sink.WriteBytes(bytes);
        }

        private static string ReadString(ref ByteReader reader)
        {
            int length = reader.ReadCount(reader.Remaining);
            return Compat.GetString(Utf8, reader.ReadBytes(length));
        }

        private static void WriteMap(ByteSink sink, IReadOnlyDictionary<string, string> map)
        {
            var keys = new List<string>(map?.Keys ?? Array.Empty<string>());
            keys.Sort(StringComparer.Ordinal);
            sink.WriteVarUInt((ulong)keys.Count);

            foreach (var key in keys)
            {
                WriteString(sink, key);
                WriteString(sink, map[key] ?? "");
            }
        }

        private static Dictionary<string, string> ReadMap(ref ByteReader reader)
        {
            int count = reader.ReadCount(reader.Remaining / 2);
            var map = new Dictionary<string, string>(count, StringComparer.Ordinal);

            for (int i = 0; i < count; i++)
            {
                string key = ReadString(ref reader);
                if (map.ContainsKey(key))
                    throw new FormatException($"the metadata key '{key}' appears twice");
                map[key] = ReadString(ref reader);
            }

            return map;
        }

        internal static void ReadExactly(Stream stream, Span<byte> buffer, string what)
        {
            int total = 0;
            var array = new byte[Math.Min(buffer.Length, 1 << 20)];

            while (total < buffer.Length)
            {
                int n = stream.Read(array, 0, Math.Min(array.Length, buffer.Length - total));
                if (n <= 0)
                    throw Error(ColPackFormatError.Truncated, $"the file ends inside {what}");
                array.AsSpan(0, n).CopyTo(buffer.Slice(total));
                total += n;
            }
        }

        internal static ColPackFormatException Error(ColPackFormatError error, string message, Exception inner = null) => new(error, message, inner);
    }


    public enum ColPackFormatError
    {
        /// <summary>The file does not start with the ColPack magic.</summary>
        NotAColPackFile,
        /// <summary>The container version is not one this build reads.</summary>
        UnknownVersion,
        /// <summary>The file ends early: cut, or not completed by its writer.</summary>
        Truncated,
        /// <summary>A CRC-32C of the header or the index does not match.</summary>
        ChecksumMismatch,
        /// <summary>The header (schema, metadata) cannot be read.</summary>
        CorruptHeader,
        /// <summary>The trailer (index, metadata) or the footer cannot be read, or disagrees with itself.</summary>
        CorruptIndex,
        /// <summary>A batch cannot be read, or disagrees with the schema or the index; the inner exception says why.</summary>
        CorruptBatch,
    }


    /// <summary>A ColPack file cannot be read. Never a partial result: the caller gets this exception instead.</summary>
    public sealed class ColPackFormatException : IOException
    {
        public ColPackFormatException(ColPackFormatError error, string message, Exception inner = null)
            : base($"ColPack file: {error}: {message}", inner)
        {
            Error = error;
        }


        public ColPackFormatError Error { get; }
    }
}
