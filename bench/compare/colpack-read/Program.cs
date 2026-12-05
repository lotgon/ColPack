// colpack-read <file.colpack> [--from MS --to MS] [--no-checksum]
//
// Reads the file into one array per column (all batches, or only the batches whose key range meets
// [from, to)), single-threaded, and prints one JSON line:
//   {"rows":..,"batches_read":..,"batches_total":..,"read_s":..,"sha256":[..],"nulls":[..]}
// read_s covers open + decode + concatenation into whole arrays (and the row filter with --from/--to).
// The checksums use the comparison's convention (see bench.py, column_digests): every column as 8-byte
// little-endian values in row order; time and int64 columns as int64 except the value columns, which are
// hashed as float64 bits so that an int64 volume equals the same volume stored as a double.
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ColPack;
using ColPack.Batches;

string path = args[0];
long? from = null, to = null;
bool checksum = true;
for (int i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--from": from = long.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--to": to = long.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--no-checksum": checksum = false; break;
        default: Console.Error.WriteLine($"unknown argument {args[i]}"); return 2;
    }
}

var sw = Stopwatch.StartNew();
using var reader = ColPackReader.Open(path);
int columnCount = reader.Schema.Columns.Count;
List<int> batchIndexes = from.HasValue
    ? reader.BatchesBetween(from.Value, to.Value - 1).ToList()
    : Enumerable.Range(0, reader.Batches.Count).ToList();

var batches = new List<TableBatch>(batchIndexes.Count);
long total = 0;
foreach (int b in batchIndexes)
{
    var batch = reader.ReadBatch(b);
    batches.Add(batch);
    total += batch.RowCount;
}

// Whole columns: long[] for time/int64, double[] for double; a null map per column (null when no nulls).
var longs = new long[columnCount][];
var doubles = new double[columnCount][];
var nulls = new bool[columnCount][];
for (int c = 0; c < columnCount; c++)
{
    if (reader.Schema.Columns[c].Type == TableColumnType.Double) doubles[c] = new double[total];
    else longs[c] = new long[total];
}

long at = 0;
foreach (var batch in batches)
{
    int n = batch.RowCount;
    for (int c = 0; c < columnCount; c++)
    {
        var col = batch.Columns[c];
        if (doubles[c] != null) Array.Copy(col.DoubleValues, 0, doubles[c], at, n);
        else Array.Copy(col.Int64Values, 0, longs[c], at, n);
        if (col.NullMap != null)
        {
            nulls[c] ??= new bool[total];
            for (int r = 0; r < n; r++) nulls[c][at + r] = col.IsNull(r);
        }
    }
    at += n;
}

// The row filter: keep the rows whose first column lies in [from, to).
long rows = total;
if (from.HasValue)
{
    var keep = new List<long>();
    var key = longs[0];
    for (long r = 0; r < total; r++)
        if (key[r] >= from.Value && key[r] < to.Value) keep.Add(r);
    rows = keep.Count;
    for (int c = 0; c < columnCount; c++)
    {
        if (doubles[c] != null) doubles[c] = keep.Select(r => doubles[c][r]).ToArray();
        else longs[c] = keep.Select(r => longs[c][r]).ToArray();
        if (nulls[c] != null) nulls[c] = keep.Select(r => nulls[c][r]).ToArray();
    }
}
sw.Stop();

var sb = new StringBuilder();
sb.Append(CultureInfo.InvariantCulture, $"{{\"rows\":{rows},\"batches_read\":{batchIndexes.Count},\"batches_total\":{reader.Batches.Count},\"read_s\":{sw.Elapsed.TotalSeconds:R}");
if (checksum)
{
    var hashes = new List<string>();
    var nullCounts = new List<long>();
    for (int c = 0; c < columnCount; c++)
    {
        var bytes = new byte[rows * 8];
        long nullCount = 0;
        for (long r = 0; r < rows; r++)
        {
            bool isNull = nulls[c] != null && nulls[c][r];
            if (isNull) nullCount++;
            long bits;
            if (isNull) bits = 0;
            else if (c == 0) bits = longs[c][r];
            else bits = doubles[c] != null ? BitConverter.DoubleToInt64Bits(doubles[c][r]) : BitConverter.DoubleToInt64Bits(longs[c][r]);
            BitConverter.TryWriteBytes(bytes.AsSpan((int)(r * 8), 8), bits);
        }
        hashes.Add(Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
        nullCounts.Add(nullCount);
    }
    sb.Append(",\"sha256\":[" + string.Join(",", hashes.Select(h => $"\"{h}\"")) + "]");
    sb.Append(",\"nulls\":[" + string.Join(",", nullCounts) + "]");
    var units = reader.Schema.Columns.Select(c => $"\"{c.Name}:{c.Type}:{c.Unit}\"");
    sb.Append(",\"schema\":[" + string.Join(",", units) + "]");
}
sb.Append('}');
Console.WriteLine(sb.ToString());
return 0;
