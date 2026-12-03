using System;
using System.Globalization;

namespace ColPack.Csv
{
    /// <summary>
    /// The text of integers and doubles in a CSV, as exact inverses: a text is accepted only in the one form the
    /// formatter writes for its value, so a packed CSV unpacks to the same bytes.
    /// <list type="bullet">
    /// <item>Int64: <c>-?(0|[1-9][0-9]*)</c>, no sign on zero.</item>
    /// <item>Double, plain: the decimal with the fewest fraction digits that reads back as the same double, with no
    /// exponent: <c>1.035</c>, <c>0.5</c>, <c>-12</c>, <c>0.30000000000000004</c>. A negative zero is <c>-0</c>.</item>
    /// <item>Double, fixed n: exactly n fraction digits: <c>1.03500</c> for n = 5.</item>
    /// </list>
    /// </summary>
    public static class NumberText
    {
        /// <summary>The longest text either formatter writes (a plain double of 1e308 has 309 digits).</summary>
        public const int MaxLength = 330;

        private static readonly double[] Pow10 =
        {
            1e0, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11,
            1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18, 1e19, 1e20, 1e21, 1e22,
        };

        private const long TwoPow53 = 1L << 53;


        // === Int64 ===

        public static bool TryParseInt64(ReadOnlySpan<byte> text, out long value)
        {
            value = 0;
            int i = 0;
            bool negative = false;

            if (text.Length > 0 && text[0] == '-')
            {
                negative = true;
                i = 1;
            }

            int digits = text.Length - i;
            if (digits < 1 || digits > 19 || text[i] == '0' && (digits > 1 || negative))
                return false;

            ulong result = 0;
            for (; i < text.Length; i++)
            {
                uint d = (uint)(text[i] - '0');
                if (d > 9)
                    return false;
                result = result * 10 + d;
            }

            if (negative ? result > (ulong)long.MaxValue + 1 : result > long.MaxValue)
                return false;

            value = negative ? (long)(0 - result) : (long)result;
            return true;
        }

        public static int FormatInt64(long value, Span<byte> destination)
        {
            int position = 0;
            ulong magnitude;

            if (value < 0)
            {
                destination[position++] = (byte)'-';
                magnitude = 0 - (ulong)value;
            }
            else
            {
                magnitude = (ulong)value;
            }

            return position + WriteDigits(magnitude, destination.Slice(position));
        }


        // === Double ===

        /// <summary>
        /// Parses <c>-?[0-9]+(\.[0-9]+)?</c>; <paramref name="fractionDigits"/> is the number of digits after the point
        /// (0 without one). Exact (correctly rounded) on every target: a fast path for at most 15 significant digits,
        /// otherwise the runtime's parser. False for any other shape (an exponent, a leading '+' or '.', spaces).
        /// </summary>
        public static bool TryParseDouble(ReadOnlySpan<byte> text, out double value, out int fractionDigits)
        {
            value = 0;
            fractionDigits = 0;
            int i = 0;
            bool negative = false;

            if (text.Length > 0 && text[0] == '-')
            {
                negative = true;
                i = 1;
            }

            int start = i;
            ulong mantissa = 0;
            int significant = 0;
            bool point = false;

            for (; i < text.Length; i++)
            {
                byte b = text[i];

                if (b == '.')
                {
                    if (point || i == start || i == text.Length - 1)
                        return false;
                    point = true;
                    continue;
                }

                uint d = (uint)(b - '0');
                if (d > 9)
                    return false;

                if (point)
                    fractionDigits++;

                if (significant > 0 || d != 0)
                {
                    significant++;
                    if (significant <= 19)
                        mantissa = mantissa * 10 + d;
                }
            }

            if (i == start)
                return false;

            if (significant <= 15 && fractionDigits <= 22)
            {
                // Both operands are exact doubles, so the quotient is the correctly rounded decimal.
                value = (double)(long)mantissa / Pow10[fractionDigits];
            }
            else
            {
                value = double.Parse(System.Text.Encoding.ASCII.GetString(text.Slice(start).ToArray()), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);
            }

            if (negative)
                value = -value;

            return true;
        }

        /// <summary>The plain text of a double (see the class); false for NaN and infinities.</summary>
        public static bool TryFormatPlain(double value, Span<byte> destination, out int written)
        {
            int hint = -1;
            return TryFormatPlain(value, destination, out written, ref hint);
        }

        /// <summary>
        /// <see cref="TryFormatPlain(double, Span{byte}, out int)"/>, trying <paramref name="hint"/> fraction digits first and
        /// leaving the digits it used there (a column's values mostly share them). The text is the same whatever the hint:
        /// two decimals of at most 15 significant digits that both read back as one double are the same number, and
        /// trailing zeros are dropped.
        /// </summary>
        public static bool TryFormatPlain(double value, Span<byte> destination, out int written, ref int hint)
        {
            written = 0;
            if (double.IsNaN(value) || double.IsInfinity(value))
                return false;

            int position = 0;
            if (BitConverter.DoubleToInt64Bits(value) < 0)
            {
                destination[position++] = (byte)'-';
                value = -value;
            }

            // Fast path: the fewest fraction digits k with which round(value * 10^k) / 10^k is exactly the value.
            if (value < 1e15)
            {
                int h = hint;
                if ((uint)h <= 15)
                {
                    double scaled = Math.Round(value * Pow10[h]);
                    if (scaled < 1e15 && scaled / Pow10[h] == value)
                    {
                        written = position + WritePlainDecimal((ulong)scaled, h, destination.Slice(position));
                        return true;
                    }
                }

                for (int k = 0; k <= 15; k++)
                {
                    double scaled = Math.Round(value * Pow10[k]);
                    if (scaled >= TwoPow53)
                        break;
                    if (scaled < 1e15 && scaled / Pow10[k] == value)
                    {
                        hint = k;
                        written = position + WritePlainDecimal((ulong)scaled, k, destination.Slice(position));
                        return true;
                    }
                }
            }

            // Otherwise the shortest round-trip digits of the runtime, written without an exponent.
            int length = WritePlainDigits(value, destination.Slice(position));
            if (length < 0)
                return false;
            written = position + length;
            return true;
        }

        /// <summary>The text of a double with exactly <paramref name="digits"/> fraction digits; false when that text does not read back as the same double.</summary>
        public static bool TryFormatFixed(double value, int digits, Span<byte> destination, out int written)
        {
            written = 0;
            if (double.IsNaN(value) || double.IsInfinity(value) || digits < 1 || digits > 15)
                return false;

            int position = 0;
            if (BitConverter.DoubleToInt64Bits(value) < 0)
            {
                destination[position++] = (byte)'-';
                value = -value;
            }

            double scaled = Math.Round(value * Pow10[digits]);
            if (scaled >= TwoPow53 || scaled / Pow10[digits] != value)
                return false;

            written = position + WriteFixed((long)scaled, digits, destination.Slice(position), trim: false);
            return true;
        }


        // === Helpers ===

        // An unsigned mantissa with `fraction` digits after the point; trailing fraction zeros dropped when `trim`.
        private static int WriteFixed(long mantissa, int fraction, Span<byte> destination, bool trim = true)
        {
            Span<byte> digits = stackalloc byte[24];
            int length = WriteDigits((ulong)mantissa, digits);

            if (trim)
            {
                while (fraction > 0 && digits[length - 1] == '0' && length > 1)
                {
                    length--;
                    fraction--;
                }

                if (fraction > 0 && mantissa == 0)
                    fraction = 0;
            }

            int position = 0;
            int integerDigits = length - fraction;

            if (integerDigits <= 0)
            {
                destination[position++] = (byte)'0';
                destination[position++] = (byte)'.';
                for (int i = 0; i < -integerDigits; i++)
                    destination[position++] = (byte)'0';
                digits.Slice(0, length).CopyTo(destination.Slice(position));
                return position + length;
            }

            digits.Slice(0, integerDigits).CopyTo(destination);
            position = integerDigits;

            if (fraction > 0)
            {
                destination[position++] = (byte)'.';
                digits.Slice(integerDigits, fraction).CopyTo(destination.Slice(position));
                position += fraction;
            }

            return position;
        }

        // Writes the shortest round-trip digits of a positive finite double without an exponent; -1 when no text of at most
        // 17 digits reads back as the value (.NET Framework's parsing is not correctly rounded: the caller then has no plain text).
        private static int WritePlainDigits(double value, Span<byte> destination)
        {
            // The fewest significant digits (1..17) that read back as the value; 17 always do.
            string best = null;
            int bestExponent = 0;

            for (int precision = 1; precision <= 17; precision++)
            {
                string candidate = value.ToString("E" + (precision - 1), CultureInfo.InvariantCulture);
                if (double.TryParse(candidate, NumberStyles.Float, CultureInfo.InvariantCulture, out double back) && back == value)
                {
                    int e = candidate.IndexOf('E');
                    best = candidate.Substring(0, e).Replace(".", "");
                    bestExponent = int.Parse(candidate.Substring(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
                    break;
                }
            }

            if (best is null)
                return -1;

            best = best.TrimEnd('0');
            if (best.Length == 0)
                best = "0";

            // value = best[0].best[1..] * 10^bestExponent
            int integerDigits = bestExponent + 1;
            int position = 0;

            if (integerDigits <= 0)
            {
                destination[position++] = (byte)'0';
                destination[position++] = (byte)'.';
                for (int i = 0; i < -integerDigits; i++)
                    destination[position++] = (byte)'0';
                foreach (char c in best)
                    destination[position++] = (byte)c;
                return position;
            }

            for (int i = 0; i < Math.Max(integerDigits, best.Length); i++)
            {
                if (i == integerDigits)
                    destination[position++] = (byte)'.';
                destination[position++] = (byte)(i < best.Length ? best[i] : '0');
            }

            return position;
        }

        // "00" to "99".
        private static readonly byte[] TwoDigits = BuildTwoDigits();

        private static byte[] BuildTwoDigits()
        {
            var table = new byte[200];
            for (int i = 0; i < 100; i++)
            {
                table[2 * i] = (byte)('0' + i / 10);
                table[2 * i + 1] = (byte)('0' + i % 10);
            }
            return table;
        }

        // mantissa / 10^fraction without trailing fraction zeros: what WriteFixed writes with trim, for a mantissa below 10^15.
        private static int WritePlainDecimal(ulong mantissa, int fraction, Span<byte> destination)
        {
            while (fraction > 0 && mantissa % 10 == 0)
            {
                mantissa /= 10;
                fraction--;
            }

            int length = 1;
            for (ulong bound = 10; length < 20 && mantissa >= bound; bound *= 10)
                length++;

            int integerDigits = length - fraction;
            int leading = integerDigits <= 0 ? 2 - integerDigits : 0; // "0." and the zeros after the point
            int total = leading + length + (fraction > 0 && integerDigits > 0 ? 1 : 0);

            // Digits from the end, the point inserted after the integer part.
            int end = total;
            int pointAt = fraction > 0 && integerDigits > 0 ? integerDigits : -1;
            int written = 0;
            while (written < length)
            {
                if (end - 1 == pointAt)
                {
                    destination[--end] = (byte)'.';
                    continue;
                }

                if (length - written >= 2 && end - 2 != pointAt && end - 1 != pointAt)
                {
                    ulong pair = mantissa % 100;
                    mantissa /= 100;
                    destination[--end] = TwoDigits[2 * pair + 1];
                    destination[--end] = TwoDigits[2 * pair];
                    written += 2;
                }
                else
                {
                    destination[--end] = (byte)('0' + mantissa % 10);
                    mantissa /= 10;
                    written++;
                }
            }

            if (leading > 0)
            {
                destination[0] = (byte)'0';
                destination[1] = (byte)'.';
                for (int i = 2; i < leading; i++)
                    destination[i] = (byte)'0';
            }

            return total;
        }

        private static int WriteDigits(ulong value, Span<byte> destination)
        {
            int length = 1;
            for (ulong bound = 10; length < 20 && value >= bound; bound *= 10)
                length++;

            int end = length;
            while (end >= 2)
            {
                ulong pair = value % 100;
                value /= 100;
                destination[--end] = TwoDigits[2 * pair + 1];
                destination[--end] = TwoDigits[2 * pair];
            }
            if (end == 1)
                destination[0] = (byte)('0' + value);

            return length;
        }
    }
}
