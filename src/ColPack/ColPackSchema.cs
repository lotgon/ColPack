using System;
using System.Collections.Generic;
using System.Linq;
using ColPack.Batches;

namespace ColPack
{
    /// <summary>
    /// One column of a ColPack file: its name, its type, and two annotations the codec does not interpret.
    /// <see cref="Unit"/> says what a time column counts (<c>s</c>, <c>ms</c>, <c>us</c>, <c>100ns</c>, <c>ns</c>, since
    /// 1970-01-01 UTC); <see cref="TextFormat"/> says how the column is written as text (see <c>Csv.ValueFormat</c>), so
    /// that a CSV unpacks to the bytes it was packed from.
    /// </summary>
    public sealed class ColumnSpec
    {
        public ColumnSpec(string name, TableColumnType type, string unit = "", string textFormat = "")
        {
            Name = name ?? throw new ArgumentNullException(nameof(name));
            Type = type;
            Unit = unit ?? "";
            TextFormat = textFormat ?? "";
        }


        public string Name { get; }

        public TableColumnType Type { get; }

        public string Unit { get; }

        public string TextFormat { get; }

        public override string ToString() => $"{Name}:{Type.ToString().ToLowerInvariant()}" + (Unit.Length > 0 ? $"[{Unit}]" : "") +
                                             (TextFormat.Length > 0 ? $" '{TextFormat}'" : "");
    }


    /// <summary>The columns of a ColPack file and its metadata (free key/value pairs, such as <c>symbol</c>).</summary>
    public sealed class ColPackSchema
    {
        public ColPackSchema(IReadOnlyList<ColumnSpec> columns, IReadOnlyDictionary<string, string> metadata = null)
        {
            if (columns is null || columns.Count == 0)
                throw new ArgumentException("A schema has at least one column.", nameof(columns));
            if (columns.Count > TableBatchCodec.MaxColumnsV2)
                throw new ArgumentException($"A schema has at most {TableBatchCodec.MaxColumnsV2} columns.", nameof(columns));
            if (columns.Any(c => c is null))
                throw new ArgumentException("A column is null.", nameof(columns));

            Columns = columns.ToArray();
            Metadata = new SortedDictionary<string, string>(
                (metadata ?? new Dictionary<string, string>()).ToDictionary(p => p.Key, p => p.Value ?? ""), StringComparer.Ordinal);
        }


        public IReadOnlyList<ColumnSpec> Columns { get; }

        public IReadOnlyDictionary<string, string> Metadata { get; }

        public int IndexOf(string name)
        {
            for (int i = 0; i < Columns.Count; i++)
                if (string.Equals(Columns[i].Name, name, StringComparison.Ordinal))
                    return i;
            return -1;
        }
    }


    /// <summary>Where one batch lies in a ColPack file and what its header says, as the file's index holds it.</summary>
    public readonly struct BatchIndexEntry
    {
        public BatchIndexEntry(long offset, int length, int rows, bool hasKeyRange, long firstKey, long lastKey)
        {
            Offset = offset;
            Length = length;
            Rows = rows;
            HasKeyRange = hasKeyRange;
            FirstKey = firstKey;
            LastKey = lastKey;
        }


        public long Offset { get; }

        public int Length { get; }

        public int Rows { get; }

        /// <summary>True when the first column is a time or int64 column without nulls; then <see cref="FirstKey"/> and <see cref="LastKey"/> are its minimum and maximum.</summary>
        public bool HasKeyRange { get; }

        public long FirstKey { get; }

        public long LastKey { get; }
    }
}
