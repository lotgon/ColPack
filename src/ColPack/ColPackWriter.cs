using System;
using System.Collections.Generic;
using System.IO;
using ColPack.Batches;

namespace ColPack
{
    /// <summary>
    /// Writes a ColPack file front to back: the header at construction, one batch per <see cref="WriteBatch"/> (or an
    /// already encoded one per <see cref="WriteEncodedBatch"/>, for callers that encode in parallel), the trailer and the
    /// footer at <see cref="Complete"/>. A file without <see cref="Complete"/> has no footer and every reader refuses it.
    /// Not thread-safe.
    /// </summary>
    public sealed class ColPackWriter : IDisposable
    {
        private readonly Stream _stream;
        private readonly bool _leaveOpen;
        private readonly List<BatchIndexEntry> _index = new();
        private long _position;
        private long _rows;
        private bool _completed;


        public ColPackWriter(Stream stream, ColPackSchema schema, bool leaveOpen = false)
        {
            _stream = stream ?? throw new ArgumentNullException(nameof(stream));
            Schema = schema ?? throw new ArgumentNullException(nameof(schema));
            _leaveOpen = leaveOpen;

            var header = ColPackFile.WriteHeader(schema);
            _stream.Write(header, 0, header.Length);
            _position = header.Length;
        }


        public ColPackSchema Schema { get; }

        /// <summary>Key/value pairs written into the trailer at <see cref="Complete"/> (known only once every row is written, such as the length of the source text).</summary>
        public IDictionary<string, string> TrailerMetadata { get; } = new SortedDictionary<string, string>(StringComparer.Ordinal);

        public long RowCount => _rows;

        public int BatchCount => _index.Count;

        public long BytesWritten => _position;


        /// <summary>Encodes the rows in batch format 2 and appends them as one batch. Their columns must be those of the schema.</summary>
        public void WriteBatch(TableBatch batch, TableBatchEncodeStats stats = null)
        {
            CheckColumns(batch);
            WriteEncodedBatch(TableBatchCodec.Encode(batch, TableBatchCodec.FormatVersion2, stats));
        }

        /// <summary>Appends a batch encoded by <see cref="TableBatchCodec"/>; its header is verified, its column types are checked against the schema when decoded.</summary>
        public void WriteEncodedBatch(byte[] encoded)
        {
            if (_completed)
                throw new InvalidOperationException("The file is completed.");

            var header = TableBatchCodec.ReadHeader(encoded);
            if (header.ColumnCount != Schema.Columns.Count)
                throw new ArgumentException($"The batch has {header.ColumnCount} columns, the schema {Schema.Columns.Count}.", nameof(encoded));

            _stream.Write(encoded, 0, encoded.Length);
            _index.Add(new BatchIndexEntry(_position, encoded.Length, header.RowCount, header.HasKeyRange, header.FirstTime, header.LastTime));
            _position += encoded.Length;
            _rows += header.RowCount;
        }

        /// <summary>Writes the trailer (index and metadata) and the footer, and flushes. The file is complete after it.</summary>
        public void Complete()
        {
            if (_completed)
                return;

            var trailer = ColPackFile.WriteTrailer(_index, new Dictionary<string, string>(TrailerMetadata), _rows);
            var footer = ColPackFile.WriteFooter(_position, trailer, _rows);
            _stream.Write(trailer, 0, trailer.Length);
            _stream.Write(footer, 0, footer.Length);
            _position += trailer.Length + footer.Length;
            _stream.Flush();
            _completed = true;
        }

        public void Dispose()
        {
            if (!_leaveOpen)
                _stream.Dispose();
        }

        private void CheckColumns(TableBatch batch)
        {
            if (batch is null)
                throw new ArgumentNullException(nameof(batch));
            if (batch.Columns.Count != Schema.Columns.Count)
                throw new ArgumentException($"The batch has {batch.Columns.Count} columns, the schema {Schema.Columns.Count}.", nameof(batch));

            for (int c = 0; c < batch.Columns.Count; c++)
                if (batch.Columns[c]?.Type != Schema.Columns[c].Type)
                    throw new ArgumentException($"Column {c} ({Schema.Columns[c].Name}) is {Schema.Columns[c].Type} in the schema, not {batch.Columns[c]?.Type}.", nameof(batch));
        }
    }
}
