using System.Diagnostics;
using System.Globalization;
using ColPack;
using ColPack.Batches;
using ColPack.Format;
using ZstdSharp;

// Measurements on a ColPack file's rows (not a test; numbers for decisions).
//   columns <file.colpack> [rowsPerBatch]   per column: bytes per row of each candidate stream, zstd 15 per column
//   batches <file.colpack> <rows>...        the whole encoder per batch size: bytes per row, encode and decode time
CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var all = args[0] == "format" ? null : Load(args[1]);

switch (args[0])
{
    case "columns":
        Columns(all, args.Length > 2 ? int.Parse(args[2]) : 65536);
        break;
    case "entropy":
        Entropy(all);
        break;
    case "format":
        Format(args[1]);
        break;
    case "batches":
        foreach (var size in args.Skip(2).Select(int.Parse))
            Batches(all, size);
        break;
}

static TableBatch Load(string path)
{
    using var reader = ColPackReader.Open(path);
    var batches = Enumerable.Range(0, reader.Batches.Count).Select(reader.ReadBatch).ToList();
    var columns = new List<TableBatchColumn>();
    for (int c = 0; c < reader.Schema.Columns.Count; c++)
    {
        var type = reader.Schema.Columns[c].Type;
        columns.Add(type == TableColumnType.Double
            ? TableBatchColumn.Double(batches.SelectMany(b => b.Columns[c].DoubleValues).ToArray())
            : new TableBatchColumn(type, batches.SelectMany(b => b.Columns[c].Int64Values).ToArray(), null));
    }
    Console.WriteLine($"{path}: {columns[0].Length:N0} rows, {new FileInfo(path).Length / (double)columns[0].Length:F3} B/row as stored");
    return new TableBatch(0, columns);
}

static long Gcd(long a, long b) { while (b != 0) (a, b) = (b, a % b); return a; }

static IEnumerable<(int Start, int Count)> Slices(long n, int size)
{
    for (long s = 0; s < n; s += size)
        yield return ((int)s, (int)Math.Min(size, n - s));
}

static long Zstd(ReadOnlySpan<byte> data, int level = 15)
{
    using var c = new Compressor(level);
    return c.Wrap(data).Length;
}

static void Columns(TableBatch all, int size)
{
    long n = all.Columns[0].Length;
    Console.WriteLine($"rows per batch {size}; bytes per row after zstd 15, one frame per column per batch");

    for (int c = 0; c < all.Columns.Count; c++)
    {
        var col = all.Columns[c];
        var results = new SortedDictionary<string, long>();

        void Add(string name, ByteSink sink) => results[name] = results.GetValueOrDefault(name) + Zstd(sink.Written);

        foreach (var (start, count) in Slices(n, size))
        {
            if (col.Type == TableColumnType.Double)
            {
                var bits = col.DoubleValues.Skip(start).Take(count).Select(d => (ulong)BitConverter.DoubleToInt64Bits(d)).ToArray();
                var mant = new long[count];
                if (DoubleColumn.TryFindDecimalExponent(bits, mant, out int e))
                {
                    for (int order = 0; order <= 2; order++)
                    {
                        var s = new ByteSink(); IntColumn.WriteVarint(s, mant, order); Add($"decimal mantissas, varint order {order}", s);
                    }
                    var b = new ByteSink(); IntColumn.Write(b, mant); Add("decimal mantissas, IntColumn.Write (best before zstd)", b);
                }
                var g = new ByteSink(); DoubleColumn.Write(g, bits); Add("DoubleColumn.Write (own choice)", g);
                var raw = new ByteSink(); foreach (var x in bits) raw.WriteUInt64(x); Add("raw 8 bytes", raw);
            }
            else
            {
                var values = col.Int64Values.AsSpan(start, count).ToArray();
                for (int order = 0; order <= 2; order++)
                {
                    var s = new ByteSink(); IntColumn.WriteVarint(s, values, order); Add($"varint order {order}", s);
                }
                var b = new ByteSink(); IntColumn.Write(b, values); Add("IntColumn.Write (best before zstd)", b);
                var raw = new ByteSink(); foreach (var x in values) raw.WriteUInt64((ulong)x); Add("raw 8 bytes", raw);

                // Byte planes (transposed raw): each of the 8 bytes of every value together.
                var planes = new byte[count * 8];
                for (int i = 0; i < count; i++)
                    for (int k = 0; k < 8; k++)
                        planes[k * count + i] = (byte)((ulong)values[i] >> (8 * k));
                results["byte planes"] = results.GetValueOrDefault("byte planes") + Zstd(planes);

                // Byte planes of the first difference (low bytes together, then the next, ...), zigzag.
                var deltaPlanes = new byte[count * 8];
                for (int i = 0; i < count; i++)
                {
                    ulong z = ZigZag.Encode(i == 0 ? values[0] : unchecked(values[i] - values[i - 1]));
                    for (int k = 0; k < 8; k++)
                        deltaPlanes[k * count + i] = (byte)(z >> (8 * k));
                }
                results["delta byte planes"] = results.GetValueOrDefault("delta byte planes") + Zstd(deltaPlanes);
                results["delta byte planes, zstd 19"] = results.GetValueOrDefault("delta byte planes, zstd 19") + Zstd(deltaPlanes, 19);

                // Values divided by their greatest common divisor, varints of order 0 and 1.
                long gcd = 0;
                foreach (var v in values) gcd = Gcd(gcd, Math.Abs(v));
                if (gcd > 1)
                {
                    var scaled = values.Select(v => v / gcd).ToArray();
                    for (int order = 0; order <= 1; order++)
                    {
                        var s = new ByteSink(); IntColumn.WriteVarint(s, scaled, order); Add($"values / gcd, varint order {order}", s);
                    }
                }

                var v1 = new ByteSink(); IntColumn.WriteVarint(v1, values, 1);
                results["varint order 1, zstd 19"] = results.GetValueOrDefault("varint order 1, zstd 19") + Zstd(v1.Written, 19);
                var v0 = new ByteSink(); IntColumn.WriteVarint(v0, values, 0);
                results["varint order 0, zstd 19"] = results.GetValueOrDefault("varint order 0, zstd 19") + Zstd(v0.Written, 19);
            }
        }

        Console.WriteLine($"column {c} ({col.Type})");
        foreach (var (name, bytes) in results.OrderBy(p => p.Value == 0 ? long.MaxValue : p.Value))
            Console.WriteLine(bytes == 0 ? $"    {name}" : $"  {bytes / (double)n,7:F3}  {name}");
    }
}

static void Batches(TableBatch all, int size)
{
    long n = all.Columns[0].Length;
    var slices = Slices(n, size).Select(s => new TableBatch(0, all.Columns.Select(c => c.Type == TableColumnType.Double
        ? TableBatchColumn.Double(c.DoubleValues.AsSpan(s.Start, s.Count).ToArray())
        : new TableBatchColumn(c.Type, c.Int64Values.AsSpan(s.Start, s.Count).ToArray(), null)).ToArray())).ToList();

    var watch = Stopwatch.StartNew();
    var encoded = slices.Select(b => TableBatchCodec.Encode(b, TableBatchCodec.FormatVersion2)).ToList();
    double encode = watch.Elapsed.TotalSeconds;

    watch.Restart();
    foreach (var e in encoded)
        TableBatchCodec.Decode(e);
    double decode = watch.Elapsed.TotalSeconds;

    long bytes = encoded.Sum(e => (long)e.Length);
    Console.WriteLine($"rows {size,8}: {bytes / (double)n:F3} B/row, encode {encode * 1e9 / n:F0} ns/row (one thread), decode {decode * 1e9 / n:F1} ns/row (one thread), {encoded.Count} batches");
}

static void Entropy(TableBatch all)
{
    long n = all.Columns[0].Length;
    double H(IEnumerable<long> xs)
    {
        var counts = new Dictionary<long, long>();
        long total = 0;
        foreach (var x in xs) { counts[x] = counts.GetValueOrDefault(x) + 1; total++; }
        return -counts.Values.Sum(c => c / (double)total * Math.Log2(c / (double)total)) / 8; // bytes per value
    }

    var t = all.Columns[0].Int64Values;
    var dt = t.Select((v, i) => i == 0 ? 0 : v - t[i - 1]).ToArray();
    Console.WriteLine($"time delta: H0 {H(dt):F3} B; zero deltas {dt.Count(d => d == 0) / (double)n:P1}; under 1 s {dt.Count(d => d < 1000) / (double)n:P1}");
    // Conditional on whether the previous delta was zero, small or large.
    var ctx = dt.Select((d, i) => (Prev: i == 0 ? 0 : Math.Min(3, (int)Math.Ceiling(Math.Log10(dt[i - 1] + 1))), d)).ToArray();
    double hc = ctx.GroupBy(x => x.Prev).Sum(g => g.Count() / (double)n * H(g.Select(x => x.d)));
    Console.WriteLine($"time delta given the magnitude of the previous: {hc:F3} B");

    long[] Mant(double[] v) { var bits = v.Select(d => (ulong)BitConverter.DoubleToInt64Bits(d)).ToArray(); var m = new long[v.Length]; DoubleColumn.TryFindDecimalExponent(bits, m, out _); return m; }
    var bid = Mant(all.Columns[1].DoubleValues);
    var ask = Mant(all.Columns[3].DoubleValues);
    var dBid = bid.Select((v, i) => i == 0 ? 0 : v - bid[i - 1]).ToArray();
    var dAsk = ask.Select((v, i) => i == 0 ? 0 : v - ask[i - 1]).ToArray();
    var spread = ask.Select((a, i) => a - bid[i]).ToArray();
    var dSpread = spread.Select((v, i) => i == 0 ? 0 : v - spread[i - 1]).ToArray();
    Console.WriteLine($"bid delta H0 {H(dBid):F3}; ask delta H0 {H(dAsk):F3}; spread H0 {H(spread):F3}; spread delta H0 {H(dSpread):F3}");
    Console.WriteLine($"joint (bid delta, ask delta) H0 {H(dBid.Select((d, i) => d * 1_000_003 + dAsk[i])):F3}; ask delta given bid delta {H(dBid.Select((d, i) => d * 1_000_003 + dAsk[i])) - H(dBid):F3}");
    var bv = all.Columns[2].Int64Values; var av = all.Columns[4].Int64Values;
    Console.WriteLine($"bid volume H0 {H(bv):F3}; ask volume H0 {H(av):F3}; repeats of previous: bid {bv.Where((v, i) => i > 0 && v == bv[i - 1]).Count() / (double)n:P1}, ask {av.Where((v, i) => i > 0 && v == av[i - 1]).Count() / (double)n:P1}");
    Console.WriteLine($"bid volume given previous: {H(bv.Select((v, i) => (i == 0 ? 0 : bv[i - 1]) * 1_000_000_007L + v)) - H(bv):F3}");
}

// Single-thread cost of decoding and of writing each column as text, per row.
static void Format(string path)
{
    using var reader = ColPack.ColPackReader.Open(path);
    var bytes = Enumerable.Range(0, reader.Batches.Count).Select(reader.ReadBatchBytes).ToList();
    long rows = reader.RowCount;
    var csv = reader.Schema.Columns.Select(c => ColPack.Csv.CsvColumn.FromSpec(c, (byte)';')).ToArray();
    for (int round = 0; round < 2; round++)
    {
        var watch = Stopwatch.StartNew();
        var batches = bytes.Select((b, i) => reader.Decode(i, b)).ToList();
        double decode = watch.Elapsed.TotalSeconds;
        var line = new List<string> { $"decode {decode * 1e9 / rows:F1}" };
        var buffer = new byte[1 << 20];
        for (int c = 0; c < csv.Length; c++)
        {
            watch.Restart();
            foreach (var batch in batches)
            {
                int position = 0;
                for (int r = 0; r < batch.RowCount; r++)
                {
                    if (position > buffer.Length - 1024) position = 0;
                    csv[c].TryFormat(batch.Columns[c], r, ref buffer, ref position);
                }
            }
            line.Add($"{csv[c].Name} {watch.Elapsed.TotalSeconds * 1e9 / rows:F1}");
        }
        Console.WriteLine("ns per row, one thread: " + string.Join(", ", line));
    }
}
