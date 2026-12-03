using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ColPack.Csv
{
    /// <summary>
    /// A fixed-width UTC time pattern such as <c>yyyy-MM-dd HH:mm:ss.fff</c>: the tokens <c>yyyy MM dd HH mm ss</c> and a
    /// run of <c>f</c> (1 to 9 fraction digits), every other character literal. A time is stored as a count of the
    /// pattern's unit since 1970-01-01 00:00:00 UTC: seconds without a fraction, then ms, us, 100ns or ns by the number
    /// of fraction digits (a pattern without a time of day counts seconds too). Parsing and formatting are exact inverses
    /// for every text the pattern accepts.
    /// </summary>
    public sealed class TimeFormat
    {
        private enum Kind : byte { Literal, Year, Month, Day, Hour, Minute, Second, Fraction }

        private readonly (Kind Kind, int Width, byte Literal)[] _tokens;
        private readonly int _fractionDigits;
        private readonly long _fractionScale; // units per fraction digit step: unitsPerSecond / 10^digits
        private readonly int _present; // bit (int)Kind set for every token kind of the pattern
        private readonly int _fractionOffset = -1; // where the fraction digits are in every text; -1 without


        [ThreadStatic] private static TimeFormat t_cachedFormat;
        [ThreadStatic] private static long t_cachedSeconds;
        [ThreadStatic] private static byte[] t_cachedText;
        [ThreadStatic] private static long t_cachedDays;
        [ThreadStatic] private static int t_cachedDate; // year * 10000 + month * 100 + day; 0 when nothing is cached

        // "00" to "99": the text of a two-digit field (month, day, hour, minute, second; all below 100).
        private static readonly byte[] TwoDigits = Enumerable.Range(0, 100).SelectMany(i => new[] { (byte)('0' + i / 10), (byte)('0' + i % 10) }).ToArray();


        private TimeFormat(string pattern, (Kind, int, byte)[] tokens, int fractionDigits)
        {
            Pattern = pattern;
            _tokens = tokens;
            _fractionDigits = fractionDigits;
            Width = 0;
            foreach (var t in tokens)
            {
                if (t.Item1 == Kind.Fraction)
                    _fractionOffset = Width;
                Width += t.Item2;
                _present |= 1 << (int)t.Item1;
            }

            (Unit, UnitsPerSecond) = fractionDigits switch
            {
                0 => ("s", 1L),
                <= 3 => ("ms", 1_000L),
                <= 6 => ("us", 1_000_000L),
                7 => ("100ns", 10_000_000L),
                _ => ("ns", 1_000_000_000L),
            };

            long scale = UnitsPerSecond;
            for (int i = 0; i < fractionDigits; i++)
                scale /= 10;
            _fractionScale = scale;
        }


        public string Pattern { get; }

        /// <summary>The unit of the stored count: <c>s</c>, <c>ms</c>, <c>us</c>, <c>100ns</c> or <c>ns</c>.</summary>
        public string Unit { get; }

        public long UnitsPerSecond { get; }

        /// <summary>The length of every text of the pattern.</summary>
        public int Width { get; }


        public static TimeFormat Parse(string pattern)
        {
            if (!TryCreate(pattern, out var format, out var error))
                throw new FormatException($"'{pattern}' is not a time pattern: {error}");
            return format;
        }

        public static bool TryCreate(string pattern, out TimeFormat format, out string error)
        {
            format = null;
            error = null;
            var tokens = new List<(Kind, int, byte)>();
            var seen = new HashSet<Kind>();
            int fraction = 0;

            for (int i = 0; i < pattern.Length;)
            {
                char c = pattern[i];
                int run = 1;
                while (i + run < pattern.Length && pattern[i + run] == c)
                    run++;

                Kind kind = c switch
                {
                    'y' when run == 4 => Kind.Year,
                    'M' when run == 2 => Kind.Month,
                    'd' when run == 2 => Kind.Day,
                    'H' when run == 2 => Kind.Hour,
                    'm' when run == 2 => Kind.Minute,
                    's' when run == 2 => Kind.Second,
                    'f' when run <= 9 => Kind.Fraction,
                    _ => Kind.Literal,
                };

                if (kind == Kind.Literal)
                {
                    if (c is 'y' or 'M' or 'd' or 'H' or 'm' or 's' or 'f' || c > 127)
                    {
                        error = $"'{new string(c, run)}' is not a token (yyyy MM dd HH mm ss f..fffffffff) and not an ASCII literal";
                        return false;
                    }

                    tokens.Add((Kind.Literal, 1, (byte)c));
                    i++;
                    continue;
                }

                if (!seen.Add(kind))
                {
                    error = $"'{new string(c, run)}' appears twice";
                    return false;
                }

                if (kind == Kind.Fraction)
                    fraction = run;

                tokens.Add((kind, run, 0));
                i += run;
            }

            if (!seen.Contains(Kind.Year) || !seen.Contains(Kind.Month) || !seen.Contains(Kind.Day))
            {
                error = "a pattern has yyyy, MM and dd";
                return false;
            }

            bool hasTime = seen.Contains(Kind.Hour);
            if (seen.Contains(Kind.Minute) && !hasTime || seen.Contains(Kind.Second) && !seen.Contains(Kind.Minute) || fraction > 0 && !seen.Contains(Kind.Second))
            {
                error = "a time of day is HH, HH:mm, HH:mm:ss or HH:mm:ss with a fraction";
                return false;
            }

            format = new TimeFormat(pattern, tokens.ToArray(), fraction);
            return true;
        }

        /// <summary>
        /// The pattern of a time text such as <c>2022-01-02 22:00:01.052</c>, <c>2022-01-02T22:00:01Z</c>,
        /// <c>2022.01.02 22:00</c> or <c>20220102</c>: digit runs of 4, 2, 2 (date), then optionally 2, 2 or 2, 2, 2
        /// (time of day) and a fraction after '.' or ','. Null when the text is not shaped like a time.
        /// </summary>
        public static string Detect(ReadOnlySpan<byte> text)
        {
            var runs = new List<(int Start, int Length)>();
            for (int i = 0; i < text.Length;)
            {
                if (IsDigit(text[i]))
                {
                    int start = i;
                    while (i < text.Length && IsDigit(text[i]))
                        i++;
                    runs.Add((start, i - start));
                }
                else
                {
                    if (text[i] > 127 || IsLetter(text[i]) && text[i] != 'T' && text[i] != 'Z')
                        return null;
                    i++;
                }
            }

            // A compact date (yyyyMMdd) only as the whole text: a digit-only value is an integer column otherwise.
            if (runs.Count == 0)
                return null;

            string[] names;
            int fractionRun = -1;

            if (runs[0].Length == 4 && runs.Count >= 3 && runs[1].Length == 2 && runs[2].Length == 2)
            {
                int timeRuns = 0;
                for (int r = 3; r < runs.Count && r < 6 && runs[r].Length == 2; r++)
                    timeRuns++;

                if (runs.Count > 3 + timeRuns)
                {
                    // One more run: a fraction after the seconds, after '.' or ','.
                    if (timeRuns != 3 || runs.Count != 7 || runs[6].Length > 9)
                        return null;
                    byte separator = text[runs[6].Start - 1];
                    if (separator != '.' && separator != ',' || runs[6].Start - 1 != runs[5].Start + 2)
                        return null;
                    fractionRun = 6;
                }

                if (timeRuns == 1)
                    return null;

                names = new[] { "yyyy", "MM", "dd", "HH", "mm", "ss" };
            }
            else
            {
                return null;
            }

            var pattern = new StringBuilder();
            int position = 0;
            for (int r = 0; r < runs.Count; r++)
            {
                for (; position < runs[r].Start; position++)
                    pattern.Append((char)text[position]);

                pattern.Append(r == fractionRun ? new string('f', runs[r].Length) : names[r]);
                position += runs[r].Length;
            }

            for (; position < text.Length; position++)
                pattern.Append((char)text[position]);

            return pattern.ToString();
        }


        /// <summary>Parses a text of exactly <see cref="Width"/> bytes; false for another shape or an invalid date or time.</summary>
        public bool TryParse(ReadOnlySpan<byte> text, out long value)
        {
            value = 0;
            if (text.Length != Width)
                return false;

            int year = 0, month = 1, day = 1, hour = 0, minute = 0, second = 0;
            long fraction = 0;
            int position = 0;

            foreach (var (kind, width, literal) in _tokens)
            {
                if (kind == Kind.Literal)
                {
                    if (text[position++] != literal)
                        return false;
                    continue;
                }

                long number = 0;
                for (int i = 0; i < width; i++)
                {
                    byte b = text[position++];
                    if (!IsDigit(b))
                        return false;
                    number = number * 10 + (b - '0');
                }

                switch (kind)
                {
                    case Kind.Year: year = (int)number; break;
                    case Kind.Month: month = (int)number; break;
                    case Kind.Day: day = (int)number; break;
                    case Kind.Hour: hour = (int)number; break;
                    case Kind.Minute: minute = (int)number; break;
                    case Kind.Second: second = (int)number; break;
                    case Kind.Fraction: fraction = number; break;
                }
            }

            if (month < 1 || month > 12 || day < 1 || day > DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 59)
                return false;

            long seconds = DaysFromCivil(year, month, day) * 86_400L + hour * 3_600L + minute * 60L + second;
            value = seconds * UnitsPerSecond + fraction * _fractionScale;
            return true;
        }

        /// <summary>Writes the text of <paramref name="value"/>; false when it has no text in this pattern (a year outside 0..9999, or a part of a second the pattern cannot show).</summary>
        public bool TryFormat(long value, Span<byte> destination, out int written)
        {
            written = 0;
            if (destination.Length < Width)
                return false;

            long seconds = FloorDiv(value, UnitsPerSecond);
            long subsecond = value - seconds * UnitsPerSecond;
            if (subsecond % _fractionScale != 0)
                return false;
            long fraction = subsecond / _fractionScale;

            // Consecutive times are often of one second: the text of the last second this thread wrote in this pattern
            // is kept, and only the fraction is written into it.
            if (ReferenceEquals(t_cachedFormat, this) && t_cachedSeconds == seconds)
            {
                t_cachedText.AsSpan(0, Width).CopyTo(destination);
                if (_fractionOffset >= 0)
                    WriteNumber(destination.Slice(_fractionOffset), fraction, _fractionDigits);
                written = Width;
                return true;
            }

            long days = FloorDiv(seconds, 86_400);
            long secondOfDay = seconds - days * 86_400;

            // Consecutive times are mostly of one day: the date of the last day this thread formatted is kept.
            long year;
            int month, day;
            if (t_cachedDate != 0 && t_cachedDays == days)
            {
                year = t_cachedDate / 10_000;
                month = t_cachedDate / 100 % 100;
                day = t_cachedDate % 100;
            }
            else
            {
                (year, month, day) = CivilFromDays(days);
                if (year < 0 || year > 9999)
                    return false;
                t_cachedDays = days;
                t_cachedDate = (int)year * 10_000 + month * 100 + day;
            }

            // A pattern without hours, minutes or seconds cannot show them.
            if (!HasToken(Kind.Hour) && secondOfDay != 0 || !HasToken(Kind.Minute) && secondOfDay % 3_600 != 0 || !HasToken(Kind.Second) && secondOfDay % 60 != 0)
                return false;

            int position = 0;
            foreach (var (kind, width, literal) in _tokens)
            {
                long number = kind switch
                {
                    Kind.Literal => -1,
                    Kind.Year => year,
                    Kind.Month => month,
                    Kind.Day => day,
                    Kind.Hour => secondOfDay / 3_600,
                    Kind.Minute => secondOfDay / 60 % 60,
                    Kind.Second => secondOfDay % 60,
                    _ => fraction,
                };

                if (kind == Kind.Literal)
                {
                    destination[position++] = literal;
                    continue;
                }

                if (width == 2)
                {
                    destination[position] = TwoDigits[2 * number];
                    destination[position + 1] = TwoDigits[2 * number + 1];
                }
                else
                {
                    for (int i = width - 1; i >= 0; i--)
                    {
                        destination[position + i] = (byte)('0' + number % 10);
                        number /= 10;
                    }
                }
                position += width;
            }

            written = position;

            t_cachedText ??= new byte[64];
            if (Width <= t_cachedText.Length)
            {
                destination.Slice(0, Width).CopyTo(t_cachedText);
                t_cachedSeconds = seconds;
                t_cachedFormat = this;
            }
            return true;
        }

        private static void WriteNumber(Span<byte> destination, long number, int width)
        {
            for (int i = width - 1; i >= 0; i--)
            {
                destination[i] = (byte)('0' + number % 10);
                number /= 10;
            }
        }

        private bool HasToken(Kind kind) => (_present & (1 << (int)kind)) != 0;

        /// <summary>The count of <see cref="Unit"/> as a <see cref="DateTime"/> (UTC), for display.</summary>
        public static DateTime ToDateTime(long value, string unit) => unit switch
        {
            "s" => DateTime.SpecifyKind(new DateTime(1970, 1, 1).AddTicks(value * TimeSpan.TicksPerSecond), DateTimeKind.Utc),
            "ms" => DateTime.SpecifyKind(new DateTime(1970, 1, 1).AddTicks(value * TimeSpan.TicksPerMillisecond), DateTimeKind.Utc),
            "us" => DateTime.SpecifyKind(new DateTime(1970, 1, 1).AddTicks(value * 10), DateTimeKind.Utc),
            "100ns" => DateTime.SpecifyKind(new DateTime(1970, 1, 1).AddTicks(value), DateTimeKind.Utc),
            "ns" => DateTime.SpecifyKind(new DateTime(1970, 1, 1).AddTicks(value / 100), DateTimeKind.Utc),
            _ => throw new ArgumentException($"unknown time unit '{unit}'", nameof(unit)),
        };

        /// <summary>A <see cref="DateTime"/> as a count of <paramref name="unit"/> since 1970-01-01 UTC (rounded down).</summary>
        public static long FromDateTime(DateTime time, string unit)
        {
            long ticks = time.ToUniversalTime().Ticks - new DateTime(1970, 1, 1).Ticks;
            return unit switch
            {
                "s" => FloorDiv(ticks, TimeSpan.TicksPerSecond),
                "ms" => FloorDiv(ticks, TimeSpan.TicksPerMillisecond),
                "us" => FloorDiv(ticks, 10),
                "100ns" => ticks,
                "ns" => ticks * 100,
                _ => throw new ArgumentException($"unknown time unit '{unit}'", nameof(unit)),
            };
        }


        private static bool IsDigit(byte b) => (uint)(b - '0') <= 9;

        private static bool IsLetter(byte b) => (uint)((b | 0x20) - 'a') <= 'z' - 'a';

        private static long FloorDiv(long a, long b)
        {
            long q = a / b;
            return (a % b != 0 && (a < 0) != (b < 0)) ? q - 1 : q;
        }

        private static int DaysInMonth(int year, int month) => month switch
        {
            2 => year % 4 == 0 && (year % 100 != 0 || year % 400 == 0) ? 29 : 28,
            4 or 6 or 9 or 11 => 30,
            _ => 31,
        };

        // Howard Hinnant's days_from_civil and civil_from_days (proleptic Gregorian, day 0 = 1970-01-01).
        internal static long DaysFromCivil(long y, int m, int d)
        {
            y -= m <= 2 ? 1 : 0;
            long era = (y >= 0 ? y : y - 399) / 400;
            long yoe = y - era * 400;
            long doy = (153 * (m + (m > 2 ? -3 : 9)) + 2) / 5 + d - 1;
            long doe = yoe * 365 + yoe / 4 - yoe / 100 + doy;
            return era * 146097 + doe - 719468;
        }

        internal static (long Year, int Month, int Day) CivilFromDays(long z)
        {
            z += 719468;
            long era = (z >= 0 ? z : z - 146096) / 146097;
            long doe = z - era * 146097;
            long yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
            long y = yoe + era * 400;
            long doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
            long mp = (5 * doy + 2) / 153;
            int d = (int)(doy - (153 * mp + 2) / 5 + 1);
            int m = (int)(mp < 10 ? mp + 3 : mp - 9);
            return (y + (m <= 2 ? 1 : 0), m, d);
        }
    }
}
