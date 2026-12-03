using System;
using System.Collections.Generic;
using System.IO;
using ColPack.Batches;

namespace ColPack
{
    /// <summary>
    /// Reads a ColPack file: the header and the trailer when opened, a batch when asked. The stream must be seekable
    /// (read a pipe into memory first). One reader is not thread-safe; open one per thread, or read the bytes of a batch
    /// under a lock and decode them anywhere with <see cref="TableBatchCodec.Decode"/>.
    /// </summary>
    public sealed class ColPackReader : IDisposable
    {
        private readonly Stream _stream;
        private readonly bool _leaveOpen;


        private ColPackReader(Stream stream, bool leaveOpen)
        {
            _stream = stream;
            _leaveOpen = leaveOpen;

            if (!stream.CanSeek)
                throw new ArgumentException("A ColPack file is read from a seekable stream.", nameof(stream));

            stream.Position = 0;
            var (schema, headerLength) = ColPackFile.ReadHeader(stream);
            var (index, metadata, rows) = ColPackFile.ReadTrailer(stream, headerLength);

            Schema = schema;
            HeaderLength = headerLength;
            Batches = index;
            TrailerMetadata = metadata;
            RowCount = rows;
        }


        public static ColPackReader Open(string path) =>
            new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.RandomAccess), leaveOpen: false);

        public static ColPackReader Open(Stream stream, bool leaveOpen = false)
        {
            try
            {
                return new ColPackReader(stream, leaveOpen);
            }
            catch
            {
                if (!leaveOpen)
                    stream.Dispose();
                throw;
            }
        }


        public ColPackSchema Schema { get; }

        public int HeaderLength { get; }

        public IReadOnlyList<BatchIndexEntry> Batches { get; }

        public IReadOnlyDictionary<string, string> TrailerMetadata { get; }

        public long RowCount { get; }

        public long FileLength => _stream.Length;


        /// <summary>The stored bytes of batch <paramref name="index"/>, unverified (<see cref="TableBatchCodec.Decode"/> verifies them).</summary>
        public byte[] ReadBatchBytes(int index)
        {
            var entry = Batches[index];
            var bytes = new byte[entry.Length];
            _stream.Position = entry.Offset;
            ColPackFile.ReadExactly(_stream, bytes, $"batch {index}");
            return bytes;
        }

        /// <summary>Reads and decodes batch <paramref name="index"/>, and checks it against the schema and the index.</summary>
        public TableBatch ReadBatch(int index) => Decode(index, ReadBatchBytes(index));

        /// <summary>Decodes the bytes of batch <paramref name="index"/> (from <see cref="ReadBatchBytes"/>) and checks them against the schema and the index. Thread-safe.</summary>
        public TableBatch Decode(int index, byte[] bytes) => Decode(index, bytes, null);

        /// <summary>
        /// Decodes the columns of batch <paramref name="index"/> whose <paramref name="wanted"/> entry is true (every column
        /// when null; the others are null in the result) and checks them against the schema and the index. Thread-safe.
        /// </summary>
        public TableBatch Decode(int index, byte[] bytes, bool[] wanted)
        {
            var entry = Batches[index];
            TableBatch batch;

            try
            {
                batch = TableBatchCodec.Decode(bytes, wanted);
            }
            catch (TableBatchFormatException ex)
            {
                throw ColPackFile.Error(ColPackFormatError.CorruptBatch, $"batch {index}: {ex.Message}", ex);
            }

            var header = TableBatchCodec.ReadHeader(bytes);
            if (header.RowCount != entry.Rows || header.HasKeyRange != entry.HasKeyRange || header.FirstTime != entry.FirstKey || header.LastTime != entry.LastKey)
                throw ColPackFile.Error(ColPackFormatError.CorruptBatch, $"batch {index} disagrees with the index");

            if (batch.Columns.Count != Schema.Columns.Count)
                throw ColPackFile.Error(ColPackFormatError.CorruptBatch, $"batch {index} has {batch.Columns.Count} columns, the schema {Schema.Columns.Count}");

            for (int c = 0; c < batch.Columns.Count; c++)
                if (batch.Columns[c] is not null && batch.Columns[c].Type != Schema.Columns[c].Type)
                    throw ColPackFile.Error(ColPackFormatError.CorruptBatch, $"batch {index}: column {c} is {batch.Columns[c].Type}, the schema says {Schema.Columns[c].Type}");

            return batch;
        }

        /// <summary>
        /// The batches that may hold rows whose first column lies in [<paramref name="from"/>, <paramref name="to"/>]:
        /// those whose key range meets it, and every batch without a key range.
        /// </summary>
        public IEnumerable<int> BatchesBetween(long from, long to)
        {
            for (int i = 0; i < Batches.Count; i++)
            {
                var e = Batches[i];
                if (!e.HasKeyRange || (e.LastKey >= from && e.FirstKey <= to))
                    yield return i;
            }
        }

        public void Dispose()
        {
            if (!_leaveOpen)
                _stream.Dispose();
        }
    }
}
