# ColPack

Lossless column compression of tables: time series, quotes, any matrix of time, int64, double and string columns,
nulls allowed. A `.colpack` file stores rows in batches, every column of a batch compressed on its own with the coder
that suits it (deltas of times, decimal mantissas of prices, dictionaries and templates of strings), then zstd.

- **CSV in, the same CSV out, byte for byte**: `colpack pack` infers the columns' types and text forms, checks every
  row while packing, and `colpack unpack` writes the file back exactly.
- **Read what you need**: a time range reads only the batches that hold it; selected columns are the only ones
  decompressed.
- **A library and a tool**: `ColPack` for .NET (netstandard2.0, net8.0) and the `colpack` command line tool (a native
  executable, no runtime needed).

Measured on 234.7 million EURCHF ticks, 76 months (CSV `date_time;bid_price;bid_volume;ask_price;ask_volume`,
times in milliseconds), every month unpacked byte for byte equal to its CSV:

| | CSV | CSV, zstd -19 | ColPack |
|---|---:|---:|---:|
| Size | 12.9 GB | 1,029 MB (4.38 B/tick) | **501 MB (2.13 B/tick)** |
| Pack | | | 0.75 M ticks/s, 41 MB/s of CSV |
| A month to CSV (3.2 M ticks) | | 0.11 s (`zstd -dc`) | 0.16 s (`colpack cat`) |
| One day of a month (`--from`, `--to`) | | the whole month | 0.1 s, start of the process included |

Per month from 1.69 to 2.99 bytes per tick. Native executable, Windows 11, 24 threads. See
[docs/format.md](docs/format.md#batch-format-2) for the batch size.

## The tool

```
colpack pack    <in.csv|in.csv.zst|-> [-o out.colpack] [--delimiter C] [--no-header] [--rows-per-batch N] [--meta key=value]...
colpack unpack  <in.colpack|-> [-o out.csv]
colpack cat     <in.colpack> [--from T] [--to T] [--columns a,b] [--format csv|tsv] [--no-header]
colpack head    <in.colpack> [-n 20]
colpack info    <in.colpack> [--json]
colpack verify  <in.colpack> [--against in.csv|in.csv.zst]
colpack convert <folder> [--from-zst] [--delete-source] [--rows-per-batch N]
```

`-` is stdin or stdout. Files are written whole or not at all. Exit codes: 0 success, 1 a data error (a damaged
file, a mismatch, a CSV that cannot round-trip), 2 bad arguments.

From R:

```r
library(data.table)
ticks <- fread(cmd = 'colpack cat "EURCHF ticks 2022-01.colpack" --from 2022-01-10 --to 2022-01-14')
```

## The library

```csharp
using ColPack;
using ColPack.Csv;

// CSV to ColPack
using (var output = File.Create("ticks.colpack"))
    CsvPacker.Pack(() => File.OpenRead("ticks.csv"), output, new CsvPackOptions());

// Batches of typed columns
using var reader = ColPackReader.Open("ticks.colpack");
foreach (int i in reader.BatchesBetween(from, to))
{
    var batch = reader.ReadBatch(i);
    long[] time = batch.Columns[0].Int64Values;
    double[] bid = batch.Columns[1].DoubleValues;
}
```

## Format

[docs/format.md](docs/format.md). The batch codec comes from
[Hierarchical Sensor Monitoring](https://github.com/SoftFx/Hierarchical-Sensor-Monitoring) (its table batches and
sealed-history column coders); format 1 batches are byte for byte HSM's.

## Windows Explorer

```
colpack shell install      # this user only, no administrator rights
colpack shell uninstall
```

Run it from a PowerShell or Command Prompt of your own, not from inside a packaged app (an MSIX app's terminal writes
the registration into its private registry, which Explorer never sees).

With `colpack-shell.dll` and `colpack-open.exe` next to `colpack.exe`, a `.colpack` file opens in Explorer as a folder (like a `.zip`)
holding one read-only item, the CSV it was packed from, with its real size and a "Rows and period" column. Copy or
drag that CSV anywhere to unpack it; double-click it to open it in the program of `.csv` files. The file's context
menu also has *Open as CSV* and *Unpack to CSV*, and `.csv` / `.csv.zst` files get *Pack to .colpack*. Without the
DLL, only these verbs are installed.

Double-click runs `colpack-open.exe`, which shows the file as a folder in the Explorer tab it was clicked in (or in a
new window). Windows 11 may ask once which program opens `.colpack` files: pick *ColPack* and *Always*. Windows does
not let a program make that choice for the user.

The DLL (C++, `native/shell`) runs inside Explorer, so it does little: it reads only a file's header, footer and
index, checking every length and CRC, and never decodes a batch. The CSV's bytes come from `colpack unpack` in a
process of its own; if that process fails, the copy fails (it never ends short). Explorer keeps the DLL loaded once
it has opened a `.colpack` file: to replace it, sign out or restart Explorer first.

## Building

```
dotnet test tests/ColPack.Tests
dotnet publish src/ColPack.Cli -c Release -r win-x64
```

The Explorer extension, from a "x64 Native Tools" prompt of Visual Studio 2022 (CMake and Ninja):

```
cmake -S native/shell -B artifacts/shell-build -G Ninja -DCMAKE_BUILD_TYPE=Release
cmake --build artifacts/shell-build
artifacts\shell-build\colpack_shell_tests.exe artifacts\shell-build\colpack-shell.dll <colpack.exe> <some.colpack> <work folder>
```

The tests check the header parser against every truncation and byte flip of a small file, then drive the DLL
through COM as Explorer does (items, details, context menu, view, the stream byte for byte, a damaged batch). Its
copy-engine test needs `colpack shell install` run first: Explorer resolves the folder through the registration.

## License

Apache-2.0. See [LICENSE](LICENSE) and [NOTICE](NOTICE).
