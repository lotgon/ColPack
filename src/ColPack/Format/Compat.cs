using System;
using System.Globalization;
using System.Text;

namespace ColPack.Format
{
    /// <summary>The few APIs the coders use that netstandard2.0 lacks, with the same results on every target.</summary>
    internal static class Compat
    {
        public static int LeadingZeroCount(ulong value)
        {
#if NET8_0_OR_GREATER
            return System.Numerics.BitOperations.LeadingZeroCount(value);
#else
            if (value == 0)
                return 64;
            int n = 0;
            if ((value & 0xFFFFFFFF00000000UL) == 0) { n += 32; value <<= 32; }
            if ((value & 0xFFFF000000000000UL) == 0) { n += 16; value <<= 16; }
            if ((value & 0xFF00000000000000UL) == 0) { n += 8; value <<= 8; }
            if ((value & 0xF000000000000000UL) == 0) { n += 4; value <<= 4; }
            if ((value & 0xC000000000000000UL) == 0) { n += 2; value <<= 2; }
            if ((value & 0x8000000000000000UL) == 0) { n += 1; }
            return n;
#endif
        }

        public static int TrailingZeroCount(ulong value)
        {
#if NET8_0_OR_GREATER
            return System.Numerics.BitOperations.TrailingZeroCount(value);
#else
            if (value == 0)
                return 64;
            int n = 0;
            while ((value & 1) == 0) { n++; value >>= 1; }
            return n;
#endif
        }

        public static int Clamp(int value, int min, int max) => value < min ? min : value > max ? max : value;

        /// <summary>The largest length of a byte array (<c>Array.MaxLength</c> on .NET 6 and later).</summary>
        public const int MaxArrayLength = 0x7FFFFFC7;

        public static bool IsFinite(double value) => !double.IsNaN(value) && !double.IsInfinity(value);

        public static bool IsAsciiDigit(char c) => (uint)(c - '0') <= 9;

        /// <summary>Parses ASCII digits only (no sign, no white space) into an int64; false when empty or above <see cref="long.MaxValue"/>.</summary>
        public static bool TryParseDigits(ReadOnlySpan<char> digits, out long value)
        {
            value = 0;
            if (digits.IsEmpty)
                return false;

            ulong result = 0;
            foreach (var c in digits)
            {
                uint d = (uint)(c - '0');
                if (d > 9)
                    return false;
                if (result > ((ulong)long.MaxValue - d) / 10)
                    return false;
                result = result * 10 + d;
            }

            value = (long)result;
            return true;
        }

        public static long ParseDigits(ReadOnlySpan<char> digits) =>
            TryParseDigits(digits, out long value) ? value : throw new FormatException("not an int64 of ASCII digits");

        public static void Append(StringBuilder builder, ReadOnlySpan<char> text)
        {
#if NET8_0_OR_GREATER
            builder.Append(text);
#else
            builder.Append(text.ToArray());
#endif
        }

        public delegate void SpanAction<TState>(Span<char> span, TState state);

        public static string CreateString<TState>(int length, TState state, SpanAction<TState> action)
        {
#if NET8_0_OR_GREATER
            return string.Create(length, (state, action), static (span, s) => s.action(span, s.state));
#else
            var buffer = new char[length];
            action(buffer, state);
            return new string(buffer);
#endif
        }

        public static void ThrowIfNull(object value, string name)
        {
            if (value is null)
                throw new ArgumentNullException(name);
        }

        public static unsafe string GetString(Encoding encoding, ReadOnlySpan<byte> bytes)
        {
            if (bytes.IsEmpty)
                return string.Empty;
            fixed (byte* p = bytes)
                return encoding.GetString(p, bytes.Length);
        }

        /// <summary>Writes the decimal digits of <paramref name="value"/> (invariant culture) and returns their count.</summary>
        public static int FormatDigits(ulong value, Span<char> destination)
        {
#if NET8_0_OR_GREATER
            value.TryFormat(destination, out int length, default, CultureInfo.InvariantCulture);
            return length;
#else
            var text = value.ToString(CultureInfo.InvariantCulture);
            text.AsSpan().CopyTo(destination);
            return text.Length;
#endif
        }
    }
}

#if !NET5_0_OR_GREATER
namespace System.Runtime.CompilerServices
{
    internal static class IsExternalInit
    {
    }
}
#endif
