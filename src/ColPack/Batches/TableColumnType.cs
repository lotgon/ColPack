namespace ColPack.Batches
{
    /// <summary>
    /// The type of a column in a batch. The numeric values are written into every batch and are part of the format:
    /// never renumber them. Types 1..3 are those of HSM table blocks and of batch format 1; <see cref="String"/> is new
    /// in batch format 2.
    /// </summary>
    public enum TableColumnType : byte
    {
        /// <summary>
        /// A time as a signed 64-bit count of a unit the caller knows (HSM: .NET ticks, 100 ns since 0001-01-01; a
        /// ColPack file: the unit its schema names). Coded as <see cref="Int64"/>; a batch's first and last time come from it.
        /// </summary>
        Time = 1,

        /// <summary>Signed 64-bit integer.</summary>
        Int64 = 2,

        /// <summary>IEEE 754 binary64; stored bit for bit (NaN payloads, infinities and -0.0 survive).</summary>
        Double = 3,

        /// <summary>A UTF-16 string without lone surrogates (stored as UTF-8). Batch format 2 and later.</summary>
        String = 4,
    }
}
