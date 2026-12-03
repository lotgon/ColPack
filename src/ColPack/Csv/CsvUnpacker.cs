using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using ColPack.Batches;

namespace ColPack.Csv
{
    public sealed class CsvWriteOptions
    {
        /// <summary>The columns to write, by index in the schema; null writes every column.</summary>
        public int[] Columns { get; set; }

        /// <summary>The delimiter; null takes the file's (<c>csv.delimiter</c>, or ',' when the file has none).</summary>
        public char? Delimiter { get; set; }

        /// <summary>Write a header line (the column names).</summary>
        public bool Header { get; set; } = true;

        /// <summary>Only the rows whose first column is at least this (the first column must be a time or int64 column).</summary>
        public long? From { get; set; }

        /// <summary>Only the rows whose first column is at most this.</summary>
        public long? To { get; set; }

        /// <summary>At most this many rows.</summary>
        public long? Limit { get; set; }

        /// <summary>Batches decoded at once.</summary>
        public int Parallelism { get; set; } = Environment.ProcessorCount;
    }


    /// <summary>Writes the rows of a ColPack file as CSV: exactly the packed CSV (<see cref="Unpack"/>) or a selection (<see cref="Write"/>).</summary>
    public static class CsvUnpacker
    {
        /// <summary>
        /// Writes the CSV the file was packed from, byte for byte: its byte order mark, its header line, its line breaks
        /// and its final line break. A file not packed from a CSV is written as <see cref="Write"/> writes it. Returns the bytes written.
        /// </summary>
        public static long Unpack(ColPackReader reader, Stream output)
        {
            var meta = reader.Schema.Metadata;
            if (!meta.TryGetValue(CsvPacker.KeyDelimiter, out var delimiter) || delimiter.Length != 1)
                return Write(reader, output, new CsvWriteOptions());

            var dialect = new Dialect
            {
                Delimiter = (byte)delimiter[0],
                Newline = meta.TryGetValue(CsvPacker.KeyNewline, out var nl) && nl == "crlf" ? "\r\n"u8.ToArray() : "\n"u8.ToArray(),
                FinalNewline = !meta.TryGetValue(CsvPacker.KeyFinalNewline, out var final) || final == "1",
                Bom = meta.TryGetValue(CsvPacker.KeyBom, out var bom) && bom == "1",
                HeaderLine = meta.TryGetValue(CsvPacker.KeyHeader, out var header) ? header : null,
            };

            return WriteRows(reader, output, Enumerable.Range(0, reader.Schema.Columns.Count).ToArray(), dialect, null, null, null, Environment.ProcessorCount);
        }

        /// <summary>Writes the selected rows and columns as CSV with a header of the column names and LF line breaks. Returns the bytes written.</summary>
        public static long Write(ColPackReader reader, Stream output, CsvWriteOptions options)
        {
            options ??= new CsvWriteOptions();
            var columns = options.Columns ?? Enumerable.Range(0, reader.Schema.Columns.Count).ToArray();
            char delimiter = options.Delimiter ??
                             (reader.Schema.Metadata.TryGetValue(CsvPacker.KeyDelimiter, out var d) && d.Length == 1 ? d[0] : ',');

            if ((options.From.HasValue || options.To.HasValue) &&
                reader.Schema.Columns[0].Type is not (TableColumnType.Time or TableColumnType.Int64))
                throw new ArgumentException("--from and --to need a first column of time or int64.");

            var dialect = new Dialect { Delimiter = (byte)delimiter, Newline = "\n"u8.ToArray(), FinalNewline = true };

            if (options.Header)
            {
                var names = columns.Select(c => reader.Schema.Columns[c].Name);
                var quoter = new CsvColumn("", CellKind.String, (byte)delimiter);
                var line = new List<byte>();
                byte[] buffer = new byte[256];
                bool first = true;
                foreach (var name in names)
                {
                    if (!first)
                        line.Add((byte)delimiter);
                    first = false;
                    int position = 0;
                    quoter.TryFormat(TableBatchColumn.String(new[] { name }), 0, ref buffer, ref position);
                    line.AddRange(buffer.Take(position));
                }
                dialect.HeaderLine = Encoding.UTF8.GetString(line.ToArray());
            }

            return WriteRows(reader, output, columns, dialect, options.From, options.To, options.Limit, options.Limit.HasValue ? 1 : options.Parallelism);
        }


        private sealed class Dialect
        {
            public byte Delimiter;
            public byte[] Newline;
            public bool FinalNewline;
            public bool Bom;
            public string HeaderLine;
        }

        private static long WriteRows(ColPackReader reader, Stream output, int[] columns, Dialect dialect, long? from, long? to, long? limit, int parallelism)
        {
            var csvColumns = columns.Select(c => CsvColumn.FromSpec(reader.Schema.Columns[c], dialect.Delimiter)).ToArray();
            long written = 0;

            void Emit(byte[] bytes, int count)
            {
                output.Write(bytes, 0, count);
                written += count;
            }

            if (dialect.Bom)
                Emit(new byte[] { 0xEF, 0xBB, 0xBF }, 3);

            // A line break is written before every line but the first, and after the last when the file had one.
            bool anyLine = false;

            if (dialect.HeaderLine is not null)
            {
                var header = Encoding.UTF8.GetBytes(dialect.HeaderLine);
                Emit(header, header.Length);
                anyLine = true;
            }

            long fromKey = from ?? long.MinValue, toKey = to ?? long.MaxValue;
            var batches = from.HasValue || to.HasValue ? reader.BatchesBetween(fromKey, toKey).ToList() : Enumerable.Range(0, reader.Batches.Count).ToList();
            long remaining = limit ?? long.MaxValue;
            var window = new Queue<Task<(byte[] Bytes, int Length, int Rows)>>();
            int next = 0;
            parallelism = Math.Max(1, parallelism);

            while ((next < batches.Count || window.Count > 0) && remaining > 0)
            {
                while (next < batches.Count && window.Count < parallelism)
                {
                    int index = batches[next++];
                    byte[] bytes = reader.ReadBatchBytes(index);
                    long cap = remaining;
                    window.Enqueue(Task.Run(() => FormatBatch(reader, index, bytes, csvColumns, columns, dialect, fromKey, toKey, cap)));
                }

                var (chunk, length, rows) = window.Dequeue().Result;
                if (rows == 0)
                    continue;

                if (anyLine)
                    Emit(dialect.Newline, dialect.Newline.Length);
                Emit(chunk, length);
                anyLine = true;
                remaining -= rows;
            }

            if (anyLine && dialect.FinalNewline)
                Emit(dialect.Newline, dialect.Newline.Length);

            output.Flush();
            return written;
        }

        // The rows of one batch as text: lines joined by the line break, without a break before the first or after the last.
        private static (byte[], int, int) FormatBatch(ColPackReader reader, int index, byte[] stored, CsvColumn[] csvColumns, int[] columns, Dialect dialect,
            long from, long to, long limit)
        {
            bool filter = from != long.MinValue || to != long.MaxValue;
            var wanted = new bool[reader.Schema.Columns.Count];
            foreach (int c in columns)
                wanted[c] = true;
            wanted[0] |= filter;

            var batch = reader.Decode(index, stored, wanted);
            var key = filter ? batch.Columns[0].Int64Values : null;
            var buffer = new byte[Math.Max(1 << 16, batch.RowCount * columns.Length * 12)];
            int position = 0, rows = 0;

            for (int r = 0; r < batch.RowCount && rows < limit; r++)
            {
                if (filter && (batch.Columns[0].IsNull(r) || key[r] < from || key[r] > to))
                    continue;

                if (rows > 0)
                    Append(ref buffer, ref position, dialect.Newline);

                for (int c = 0; c < columns.Length; c++)
                {
                    if (c > 0)
                        Append(ref buffer, ref position, dialect.Delimiter);

                    if (!csvColumns[c].TryFormat(batch.Columns[columns[c]], r, ref buffer, ref position))
                        throw new ColPackFormatException(ColPackFormatError.CorruptBatch,
                            $"batch {index} row {r}: the value of column {csvColumns[c].Name} has no text in the form {csvColumns[c].TextFormat}");
                }

                rows++;
            }

            return (buffer, position, rows);
        }

        private static void Append(ref byte[] buffer, ref int position, byte value)
        {
            if (position >= buffer.Length)
                Array.Resize(ref buffer, buffer.Length * 2);
            buffer[position++] = value;
        }

        private static void Append(ref byte[] buffer, ref int position, byte[] value)
        {
            if (position + value.Length > buffer.Length)
                Array.Resize(ref buffer, Math.Max(buffer.Length * 2, position + value.Length));
            value.CopyTo(buffer, position);
            position += value.Length;
        }
    }
}
