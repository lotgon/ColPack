using System;
using System.Buffers.Binary;

namespace ColPack.Format
{
    /// <summary>
    /// CRC-32C (Castagnoli, reflected polynomial 0x82F63B78) without the final inversion: the caller starts from
    /// <see cref="uint.MaxValue"/> and inverts the result (<c>~Crc32C.Update(uint.MaxValue, data)</c>), and can chain
    /// calls over several spans. Hardware instructions on .NET 8, a slicing-by-8 table elsewhere; both give the same
    /// value (tested).
    /// </summary>
    public static class Crc32C
    {
        internal const uint Polynomial = 0x82F63B78;

        /// <summary>Continues the running CRC <paramref name="crc"/> over <paramref name="data"/>; no inversion either side.</summary>
        public static uint Update(uint crc, ReadOnlySpan<byte> data)
        {
#if NET8_0_OR_GREATER
            while (data.Length >= 8)
            {
                crc = System.Numerics.BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data));
                data = data.Slice(8);
            }

            foreach (var b in data)
                crc = System.Numerics.BitOperations.Crc32C(crc, b);

            return crc;
#else
            return UpdateSoftware(crc, data);
#endif
        }

        /// <summary>The table implementation, on every target (so tests on .NET 8 compare it with the hardware one).</summary>
        internal static uint UpdateSoftware(uint crc, ReadOnlySpan<byte> data)
        {
            var t = Tables;

            while (data.Length >= 8)
            {
                uint low = BinaryPrimitives.ReadUInt32LittleEndian(data) ^ crc;
                uint high = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(4));
                crc = t[7 * 256 + (low & 0xFF)] ^ t[6 * 256 + ((low >> 8) & 0xFF)] ^ t[5 * 256 + ((low >> 16) & 0xFF)] ^ t[4 * 256 + (low >> 24)]
                    ^ t[3 * 256 + (high & 0xFF)] ^ t[2 * 256 + ((high >> 8) & 0xFF)] ^ t[1 * 256 + ((high >> 16) & 0xFF)] ^ t[high >> 24];
                data = data.Slice(8);
            }

            foreach (var b in data)
                crc = t[(crc ^ b) & 0xFF] ^ (crc >> 8);

            return crc;
        }

        private static readonly uint[] Tables = BuildTables();

        private static uint[] BuildTables()
        {
            var t = new uint[8 * 256];

            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++)
                    c = (c & 1) != 0 ? (c >> 1) ^ Polynomial : c >> 1;
                t[i] = c;
            }

            for (int i = 0; i < 256; i++)
                for (int s = 1; s < 8; s++)
                    t[s * 256 + i] = t[(s - 1) * 256 + i] >> 8 ^ t[t[(s - 1) * 256 + i] & 0xFF];

            return t;
        }
    }
}
