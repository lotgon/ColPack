using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using ColPack;
using ColPack.Batches;
using ColPack.Csv;
using ZstdSharp;

namespace ColPack.Cli
{
    internal static partial class Program
    {
        private const int ExitOk = 0, ExitData = 1, ExitUsage = 2;

        private const string Usage = """
            colpack - lossless column compression of CSV tables (time series, quotes, matrices)

            Usage:
              colpack pack    <in.csv|in.csv.zst|-> [-o out.colpack] [--delimiter C] [--no-header]
                              [--rows-per-batch N] [--meta key=value]...
              colpack unpack  <in.colpack|-> [-o out.csv]           the CSV it was packed from, byte for byte
              colpack cat     <in.colpack> [--from T] [--to T] [--columns a,b] [--format csv|tsv] [--no-header]
              colpack head    <in.colpack> [-n 20]
              colpack info    <in.colpack> [--json]
              colpack verify  <in.colpack> [--against in.csv|in.csv.zst]
              colpack convert <folder> [--from-zst] [--delete-source] [--rows-per-batch N]
              colpack shell   install | uninstall                  Windows: open .colpack files from Explorer (this user)

            Files are written whole or not at all (a temporary file renamed at the end). '-' is stdin or stdout.
            T is a time ('2022-01-15', '2022-01-15 12:30', '2022-01-15T12:30:00.250Z', UTC) or, for an int64
            first column, a number; both ends are inclusive.

            Exit codes: 0 success, 1 data error (damaged file, a mismatch in verify, a CSV that cannot round-trip),
            2 bad arguments.

            Examples:
              colpack pack "EURCHF ticks 2022-01.csv.zst" --meta symbol=EURCHF
              colpack info "EURCHF ticks 2022-01.colpack" --json
              colpack cat "EURCHF ticks 2022-01.colpack" --from "2022-01-10" --to "2022-01-10 23:59:59.999" --columns date_time,bid_price
              colpack verify "EURCHF ticks 2022-01.colpack" --against "EURCHF ticks 2022-01.csv.zst"
              colpack convert Quotes/Ticks/EURCHF --from-zst
            """;


        private static int Main(string[] args)
        {
            try
            {
                if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
                {
                    Console.Out.WriteLine(Usage);
                    return args.Length == 0 ? ExitUsage : ExitOk;
                }

                if (args[0] is "--version" or "version")
                {
                    Console.Out.WriteLine("colpack " + typeof(Program).Assembly.GetName().Version?.ToString(3));
                    return ExitOk;
                }

                var a = new Args(args.Skip(1).ToArray());
                if (a.Flag("-h") || a.Flag("--help"))
                {
                    Console.Out.WriteLine(Usage);
                    return ExitOk;
                }

                return args[0] switch
                {
                    "pack" => Pack(a),
                    "unpack" => Unpack(a),
                    "cat" => Cat(a, head: false),
                    "head" => Cat(a, head: true),
                    "info" => Info(a),
                    "verify" => Verify(a),
                    "convert" => Convert(a),
                    "shell" => Shell(a),
                    _ => throw new UsageException($"unknown command '{args[0]}' (colpack --help)"),
                };
            }
            catch (UsageException ex)
            {
                Console.Error.WriteLine("colpack: " + ex.Message);
                return ExitUsage;
            }
            catch (Exception ex) when (ex is ColPackFormatException or CsvPackException or TableBatchFormatException or DataException or InvalidDataException or ZstdException)
            {
                Console.Error.WriteLine("colpack: " + ex.Message);
                return ExitData;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine("colpack: " + ex.Message);
                return ExitData;
            }
        }


        // === Commands ===

        private static int Pack(Args a)
        {
            string input = a.Positional(0, "the CSV to pack");
            string output = a.Value("-o") ?? (input == "-" ? "-" : DefaultOutput(input));
            var options = PackOptions(a);
            a.EnsureAllUsed();

            string spooled = null;
            try
            {
                if (input == "-")
                {
                    spooled = Path.GetTempFileName();
                    using (var file = File.Create(spooled))
                        Console.OpenStandardInput().CopyTo(file);
                    input = spooled;
                }

                var watch = Stopwatch.StartNew();
                var stats = new TableBatchEncodeStats();
                var result = WriteAtomically(output, stream => CsvPacker.Pack(() => OpenCsv(input), stream, options, stats));

                Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"packed {result.Rows:N0} rows into {result.Batches} batches: {result.FileBytes:N0} bytes, {(double)result.FileBytes / Math.Max(1, result.Rows):F2} per row " +
                    $"(CSV {result.CsvBytes:N0}), {watch.Elapsed.TotalSeconds:F2} s"));
                return ExitOk;
            }
            finally
            {
                if (spooled is not null)
                    File.Delete(spooled);
            }
        }

        private static int Unpack(Args a)
        {
            string input = a.Positional(0, "the ColPack file");
            string output = a.Value("-o") ?? "-";
            a.EnsureAllUsed();

            using var reader = OpenColPack(input);
            WriteAtomically(output, stream => CsvUnpacker.Unpack(reader, stream));
            return ExitOk;
        }

        private static int Cat(Args a, bool head)
        {
            string input = a.Positional(0, "the ColPack file");
            using var reader = OpenColPack(input);
            var schema = reader.Schema;
            var options = new CsvWriteOptions();

            if (head)
            {
                options.Limit = a.Long("-n") ?? 20;
            }
            else
            {
                options.From = ParseKey(a.Value("--from"), schema, roundUp: false);
                options.To = ParseKey(a.Value("--to"), schema, roundUp: true);
                options.Limit = a.Long("-n");
            }

            if (a.Value("--columns") is { } names)
                options.Columns = names.Split(',').Select(n =>
                {
                    int i = schema.IndexOf(n.Trim());
                    return i >= 0 ? i : throw new UsageException($"no column '{n.Trim()}' (columns: {string.Join(",", schema.Columns.Select(c => c.Name))})");
                }).ToArray();

            switch (a.Value("--format") ?? "csv")
            {
                case "csv": break;
                case "tsv": options.Delimiter = '\t'; break;
                default: throw new UsageException("--format is csv or tsv");
            }

            options.Header = !a.Flag("--no-header");
            a.EnsureAllUsed();

            using var stdout = new BufferedStream(Console.OpenStandardOutput(), 1 << 20);
            CsvUnpacker.Write(reader, stdout, options);
            return ExitOk;
        }

        private static int Info(Args a)
        {
            string input = a.Positional(0, "the ColPack file");
            bool json = a.Flag("--json");
            a.EnsureAllUsed();

            using var reader = OpenColPack(input);
            var schema = reader.Schema;
            var first = reader.Batches.Where(b => b.HasKeyRange).Select(b => (long?)b.FirstKey).DefaultIfEmpty().Min();
            var last = reader.Batches.Where(b => b.HasKeyRange).Select(b => (long?)b.LastKey).DefaultIfEmpty().Max();
            var key = schema.Columns[0];
            int version = reader.Batches.Count > 0 ? TableBatchCodec.ReadHeader(reader.ReadBatchBytes(0)).FormatVersion : TableBatchCodec.LatestFormatVersion;
            double perRow = (double)reader.FileLength / Math.Max(1, reader.RowCount);

            if (json)
            {
                using var stdout = Console.OpenStandardOutput();
                using var w = new Utf8JsonWriter(stdout, new JsonWriterOptions { Indented = true });
                w.WriteStartObject();
                w.WriteString("file", input);
                w.WriteNumber("rows", reader.RowCount);
                w.WriteNumber("bytes", reader.FileLength);
                w.WriteNumber("bytesPerRow", Math.Round(perRow, 3));
                w.WriteNumber("batches", reader.Batches.Count);
                w.WriteNumber("batchFormat", version);
                w.WriteNumber("containerVersion", ColPackFile.ContainerVersion);
                if (first.HasValue)
                {
                    w.WriteString("first", KeyText(first.Value, key));
                    w.WriteString("last", KeyText(last.Value, key));
                }
                w.WriteStartArray("columns");
                foreach (var c in schema.Columns)
                {
                    w.WriteStartObject();
                    w.WriteString("name", c.Name);
                    w.WriteString("type", c.Type.ToString().ToLowerInvariant());
                    if (c.Unit.Length > 0) w.WriteString("unit", c.Unit);
                    if (c.TextFormat.Length > 0) w.WriteString("textFormat", c.TextFormat);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteStartObject("metadata");
                foreach (var p in schema.Metadata.Concat(reader.TrailerMetadata).OrderBy(p => p.Key, StringComparer.Ordinal))
                    w.WriteString(p.Key, p.Value);
                w.WriteEndObject();
                w.WriteEndObject();
                w.Flush();
                stdout.WriteByte((byte)'\n');
                return ExitOk;
            }

            var o = Console.Out;
            o.WriteLine($"file       {input}");
            o.WriteLine(string.Create(CultureInfo.InvariantCulture, $"rows       {reader.RowCount:N0}"));
            o.WriteLine(string.Create(CultureInfo.InvariantCulture, $"bytes      {reader.FileLength:N0} ({perRow:F2} per row)"));
            if (reader.TrailerMetadata.TryGetValue(CsvPacker.KeyBytes, out var csvBytes) && long.TryParse(csvBytes, out long csv))
                o.WriteLine(string.Create(CultureInfo.InvariantCulture, $"csv bytes  {csv:N0} (ratio {(double)csv / Math.Max(1, reader.FileLength):F1})"));
            o.WriteLine($"batches    {reader.Batches.Count} (batch format {version}, container {ColPackFile.ContainerVersion})");
            if (first.HasValue)
            {
                o.WriteLine($"first      {KeyText(first.Value, key)}");
                o.WriteLine($"last       {KeyText(last.Value, key)}");
            }
            o.WriteLine("columns");
            foreach (var c in schema.Columns)
                o.WriteLine("  " + c);
            var meta = schema.Metadata.Where(p => !p.Key.StartsWith("csv.", StringComparison.Ordinal)).ToList();
            if (meta.Count > 0)
            {
                o.WriteLine("metadata");
                foreach (var p in meta)
                    o.WriteLine($"  {p.Key}={p.Value}");
            }
            return ExitOk;
        }

        private static int Verify(Args a)
        {
            string input = a.Positional(0, "the ColPack file");
            string against = a.Value("--against");
            a.EnsureAllUsed();

            var watch = Stopwatch.StartNew();
            using var reader = OpenColPack(input);
            VerifyBatches(reader);

            if (against is not null)
                CompareWithSource(reader, against);

            Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"ok: {reader.RowCount:N0} rows in {reader.Batches.Count} batches{(against is null ? "" : ", identical to " + against)}, {watch.Elapsed.TotalSeconds:F2} s"));
            return ExitOk;
        }

        private static int Convert(Args a)
        {
            string folder = a.Positional(0, "the folder");
            bool fromZst = a.Flag("--from-zst");
            bool delete = a.Flag("--delete-source");
            var options = PackOptions(a);
            a.EnsureAllUsed();

            if (!Directory.Exists(folder))
                throw new UsageException($"no folder '{folder}'");

            var sources = Directory.GetFiles(folder, fromZst ? "*.csv.zst" : "*.csv").OrderBy(f => f, StringComparer.Ordinal).ToList();
            if (sources.Count == 0)
                throw new UsageException($"no {(fromZst ? "*.csv.zst" : "*.csv")} in '{folder}'");

            int failed = 0;
            long rows = 0, csvBytes = 0, sourceBytes = 0, packedBytes = 0;
            var total = Stopwatch.StartNew();

            foreach (var source in sources)
            {
                string target = DefaultOutput(source);
                var watch = Stopwatch.StartNew();

                try
                {
                    var result = File.Exists(target)
                        ? null
                        : WriteAtomically(target, stream => CsvPacker.Pack(() => OpenCsv(source), stream, options));

                    using (var reader = OpenColPack(target))
                    {
                        VerifyBatches(reader);
                        CompareWithSource(reader, source);
                        rows += reader.RowCount;
                        packedBytes += reader.FileLength;
                        csvBytes += reader.TrailerMetadata.TryGetValue(CsvPacker.KeyBytes, out var b) && long.TryParse(b, out long n) ? n : 0;
                    }

                    sourceBytes += new FileInfo(source).Length;

                    if (delete)
                        File.Delete(source);

                    Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                        $"{(result is null ? "verified" : "packed  ")} {Path.GetFileName(target)}: {new FileInfo(target).Length:N0} bytes, {watch.Elapsed.TotalSeconds:F1} s{(delete ? ", source deleted" : "")}"));
                }
                catch (Exception ex) when (ex is ColPackFormatException or CsvPackException or TableBatchFormatException or DataException or ZstdException or IOException)
                {
                    failed++;
                    Console.Error.WriteLine($"FAILED   {Path.GetFileName(source)}: {ex.Message}");
                }
            }

            Console.Error.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"{sources.Count - failed} of {sources.Count} files: {rows:N0} rows, {packedBytes:N0} bytes ({(double)packedBytes / Math.Max(1, rows):F3} per row), " +
                $"sources {sourceBytes:N0} bytes ({(double)sourceBytes / Math.Max(1, rows):F3} per row), CSV {csvBytes:N0} bytes, {total.Elapsed.TotalSeconds:F0} s"));
            return failed == 0 ? ExitOk : ExitData;
        }


        // === Helpers ===

        private static CsvPackOptions PackOptions(Args a)
        {
            var options = new CsvPackOptions();
            if (a.Value("--delimiter") is { } d)
                options.Delimiter = d == "\\t" || d == "tab" ? '\t' : d.Length == 1 ? d[0] : throw new UsageException("--delimiter is one character (or \\t)");
            options.HasHeader = !a.Flag("--no-header");
            if (a.Long("--rows-per-batch") is { } r)
                options.RowsPerBatch = r is >= 1 and <= TableBatchCodec.MaxRowsV2 ? (int)r : throw new UsageException($"--rows-per-batch is 1..{TableBatchCodec.MaxRowsV2}");
            foreach (var m in a.Values("--meta"))
            {
                int eq = m.IndexOf('=');
                if (eq <= 0)
                    throw new UsageException("--meta is key=value");
                options.Metadata[m.Substring(0, eq)] = m.Substring(eq + 1);
            }
            return options;
        }

        private static void VerifyBatches(ColPackReader reader)
        {
            var bytes = Enumerable.Range(0, reader.Batches.Count).Select(reader.ReadBatchBytes).ToArray();
            Parallel.For(0, bytes.Length, i => reader.Decode(i, bytes[i]));
        }

        private static void CompareWithSource(ColPackReader reader, string source)
        {
            using var expected = OpenCsv(source);
            using var comparing = new ComparingStream(expected);
            CsvUnpacker.Unpack(reader, comparing);
            comparing.Finish();
        }

        /// <summary>A CSV file, decompressed when its name ends with .zst.</summary>
        private static Stream OpenCsv(string path)
        {
            var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
            return path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase) ? new DecompressionStream(file, 1 << 20) : file;
        }

        private static ColPackReader OpenColPack(string path)
        {
            if (path == "-")
            {
                var memory = new MemoryStream();
                Console.OpenStandardInput().CopyTo(memory);
                return ColPackReader.Open(memory);
            }

            if (!File.Exists(path))
                throw new UsageException($"no file '{path}'");
            return ColPackReader.Open(path);
        }

        private static string DefaultOutput(string input)
        {
            string name = input;
            if (name.EndsWith(".zst", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);
            if (name.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".tsv", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(0, name.Length - 4);
            return name + ColPackFile.Extension;
        }

        // Writes to a temporary file next to the target and renames it at the end: never a half-written file.
        private static T WriteAtomically<T>(string path, Func<Stream, T> write)
        {
            if (path == "-")
            {
                using var stdout = new BufferedStream(Console.OpenStandardOutput(), 1 << 20);
                return write(stdout);
            }

            string temp = path + ".tmp-" + Environment.ProcessId.ToString(CultureInfo.InvariantCulture);
            try
            {
                T result;
                using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20))
                    result = write(file);
                File.Move(temp, path, overwrite: true);
                return result;
            }
            catch
            {
                File.Delete(temp);
                throw;
            }
        }

        private static long? ParseKey(string text, ColPackSchema schema, bool roundUp)
        {
            if (text is null)
                return null;

            var key = schema.Columns[0];
            if (key.Type == TableColumnType.Int64)
                return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long n) ? n : throw new UsageException($"'{text}' is not an integer");
            if (key.Type != TableColumnType.Time)
                throw new UsageException("--from and --to need a first column of time or int64");

            if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var time))
                throw new UsageException($"'{text}' is not a time (2022-01-15, 2022-01-15 12:30, 2022-01-15T12:30:00.250Z)");

            long value = TimeFormat.FromDateTime(time, key.Unit);
            // A date alone as the upper end means the whole day.
            if (roundUp && text.Trim().Length <= 10)
                value = TimeFormat.FromDateTime(time.AddDays(1), key.Unit) - 1;
            return value;
        }

        private static string KeyText(long value, ColumnSpec key)
        {
            if (key.Type != TableColumnType.Time)
                return value.ToString(CultureInfo.InvariantCulture);

            var format = TimeFormat.TryCreate(key.TextFormat, out var f, out _) && f.Unit == key.Unit ? f : TimeFormat.Parse(CsvTimePattern(key.Unit));
            var buffer = new byte[64];
            return format.TryFormat(value, buffer, out int n) ? Encoding.ASCII.GetString(buffer, 0, n) : value.ToString(CultureInfo.InvariantCulture);
        }

        private static string CsvTimePattern(string unit) => unit switch
        {
            "s" => "yyyy-MM-dd HH:mm:ss",
            "ms" => "yyyy-MM-dd HH:mm:ss.fff",
            "us" => "yyyy-MM-dd HH:mm:ss.ffffff",
            "100ns" => "yyyy-MM-dd HH:mm:ss.fffffff",
            _ => "yyyy-MM-dd HH:mm:ss.fffffffff",
        };
    }


    internal sealed class UsageException(string message) : Exception(message);

    internal sealed class DataException(string message) : Exception(message);


    /// <summary>A write-only stream that compares what is written with an expected stream and fails at the first difference.</summary>
    internal sealed class ComparingStream(Stream expected) : Stream
    {
        private readonly byte[] _buffer = new byte[1 << 20];
        private long _offset;

        public override void Write(byte[] buffer, int offset, int count)
        {
            while (count > 0)
            {
                int n = expected.Read(_buffer, 0, Math.Min(count, _buffer.Length));
                if (n <= 0)
                    throw new DataException($"the unpacked CSV is longer than the source ({_offset:N0} bytes)");

                for (int i = 0; i < n; i++)
                    if (_buffer[i] != buffer[offset + i])
                        throw new DataException($"the unpacked CSV differs from the source at byte {_offset + i:N0}");

                _offset += n;
                offset += n;
                count -= n;
            }
        }

        public void Finish()
        {
            if (expected.Read(_buffer, 0, 1) > 0)
                throw new DataException($"the unpacked CSV is shorter than the source ({_offset:N0} bytes)");
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => _offset;
        public override long Position { get => _offset; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }


    /// <summary>The arguments after the command: positionals, flags, and options with a value; every one must be used.</summary>
    internal sealed class Args
    {
        private readonly List<string> _positional = new();
        private readonly List<(string Name, string Value)> _options = new();
        private readonly HashSet<string> _flags = new();
        private readonly HashSet<string> _used = new();

        private static readonly HashSet<string> Valued = new() { "-o", "-n", "--delimiter", "--rows-per-batch", "--meta", "--from", "--to", "--columns", "--format", "--against" };

        public Args(string[] args)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (arg.Length > 1 && arg[0] == '-' && arg != "-")
                {
                    if (Valued.Contains(arg))
                    {
                        if (i + 1 >= args.Length)
                            throw new UsageException($"{arg} needs a value");
                        _options.Add((arg, args[++i]));
                    }
                    else
                    {
                        _flags.Add(arg);
                    }
                }
                else
                {
                    _positional.Add(arg);
                }
            }
        }

        public string Positional(int index, string what)
        {
            if (index >= _positional.Count)
                throw new UsageException($"missing {what} (colpack --help)");
            _used.Add("#" + index);
            return _positional[index];
        }

        public bool Flag(string name)
        {
            _used.Add(name);
            return _flags.Contains(name);
        }

        public string Value(string name)
        {
            _used.Add(name);
            var values = _options.Where(o => o.Name == name).ToList();
            if (values.Count > 1)
                throw new UsageException($"{name} is given twice");
            return values.Count == 1 ? values[0].Value : null;
        }

        public IEnumerable<string> Values(string name)
        {
            _used.Add(name);
            return _options.Where(o => o.Name == name).Select(o => o.Value).ToList();
        }

        public long? Long(string name)
        {
            var text = Value(name);
            if (text is null)
                return null;
            return long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out long n) ? n : throw new UsageException($"{name} is a whole number, not '{text}'");
        }

        public void EnsureAllUsed()
        {
            for (int i = 0; i < _positional.Count; i++)
                if (!_used.Contains("#" + i))
                    throw new UsageException($"unexpected argument '{_positional[i]}'");
            foreach (var f in _flags)
                if (!_used.Contains(f))
                    throw new UsageException($"unknown option '{f}'");
            foreach (var o in _options)
                if (!_used.Contains(o.Name))
                    throw new UsageException($"option '{o.Name}' does not apply here");
        }
    }
}
