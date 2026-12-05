# ColPack against other storage formats: results

Measured 2026-12-05 on the 76 months of EURCHF ticks (2020-08 … 2026-11): 234,723,700 ticks, CSV
`date_time;bid_price;bid_volume;ask_price;ask_volume`, times in milliseconds, 12.91 GB of CSV (55.0 B/tick).
No cell is empty in any month; times never go back; 503,706 ticks repeat the previous tick's time. How to rerun:
[README.md](README.md). Raw numbers: `results/` (`sizes/<month>.json`, `speed.json`, `explore.json`,
`duckdb_one_file.json`, `versions.txt`, `tables.md`).

## Size: all 76 months

Each month is one file (one database, one MergeTree table) of its own, as the `.colpack` and `.csv.zst` files are;
the sizes are summed. "Values equal": every value read back equals the source (row count, SHA-256 of each column as
int64 ms / float64 bits, null counts). "CSV byte for byte": the CSV it gives back equals the source file.

| Format | Size, MB | B/tick | × ColPack | B/tick per month, min – max | Values equal | CSV byte for byte |
|---|---:|---:|---:|---|---|---|
| **ColPack** | **501** | **2.13** | 1.00 | 1.69 (2024-10) – 2.99 (2021-02) | 76/76 | 76/76 |
| Parquet, tuned | 629 | 2.68 | 1.26 | 2.15 (2024-10) – 3.51 (2021-04) | 76/76 | no, values only |
| ClickHouse MergeTree, tuned codecs | 637 | 2.72 | 1.27 | 2.11 (2024-10) – 3.72 (2021-02) | 76/76 | no, values only |
| Arrow IPC (Feather v2), tuned | 766 | 3.26 | 1.53 | 2.75 (2024-10) – 4.14 (2021-02) | 76/76 | no, values only |
| CSV + xz -9 | 909 | 3.87 | 1.82 | 3.29 (2024-10) – 4.78 (2021-01) | 76/76 | 76/76 |
| Arrow IPC (Feather v2), zstd default | 925 | 3.94 | 1.85 | 3.16 (2024-10) – 5.13 (2021-01) | 76/76 | no, values only |
| Parquet, pyarrow defaults + zstd | 1,023 | 4.36 | 2.04 | 3.63 (2024-10) – 5.52 (2021-04) | 76/76 | no, values only |
| CSV + zstd -19 | 1,030 | 4.39 | 2.06 | 3.76 (2024-10) – 5.42 (2021-04) | 76/76 | 76/76 |
| CSV + zstd --ultra -22 --long=31 | 1,030 | 4.39 | 2.06 | 3.77 (2024-11) – 5.42 (2021-04) | 76/76 | 76/76 |
| ClickHouse MergeTree, default codec | 1,383 | 5.89 | 2.76 | 3.25 (2024-10) – 11.83 (2021-01) | 76/76 | no, values only |
| CSV + gzip -9 | 1,399 | 5.96 | 2.79 | 5.26 (2024-10) – 7.06 (2021-01) | 76/76 | 76/76 |
| DuckDB database file | 1,754 | 7.47 | 3.50 | 4.37 (2026-03) – 10.39 (2021-12) | 76/76 | no, values only |
| DuckDB, one file for all 76 months | 1,735 | 7.39 | 3.47 | | (copied from the checked month files) | no, values only |

(MB = 10⁶ bytes.) The best competitor of each month is tuned Parquet (41 months) or tuned ClickHouse (35 months);
ColPack is 0.75 – 0.87 of it in every month, never larger. The given `*.csv.zst` files total 1,029 MB, as
`zstd -19` here.

Where the bytes go, 2023-01 (4.84 M ticks), bytes per tick per column:

| Column | ColPack | Parquet, tuned | ClickHouse, tuned |
|---|---:|---:|---:|
| date_time | 1.164 | 1.268 | 1.208 |
| bid_price | 0.279 | 0.494 | 0.512 |
| bid_volume | 0.159 | 0.193 | 0.214 |
| ask_price | 0.278 | 0.493 | 0.516 |
| ask_volume | 0.053 | 0.062 | 0.077 |
| total (file) | 1.935 | 2.510 | 2.530 |

ColPack's lead is mostly the prices (decimal mantissas: ~43% smaller than the best of Parquet and ClickHouse); on the
time column, over half of every format's bytes, it is only 4 – 8% smaller, and ClickHouse's `Delta, T64, ZSTD(22)` is a little
smaller than ColPack's on 2026-11 (2.82 MB against 2.88 MB). ColPack column sizes from `colpack_columns.py`; the
others from `results/explore.json`.

## Speed: three months

2020-08 (1.85 M ticks, 102 MB of CSV), 2023-01 (4.84 M, 268 MB), 2026-11 (2.15 M, 118 MB). Median of 3 runs, every
run a fresh process pinned to one CPU (`taskset`) with every library set to one thread; files in the page cache.
The "ColPack, 24 threads" row is `colpack pack` / `colpack cat` with their default parallelism, unpinned.

**Write: the CSV file → the format, M ticks/s**

| Format | 2020-08 | 2023-01 | 2026-11 |
|---|---:|---:|---:|
| CSV + gzip -9 | 0.21 | 0.23 | 0.26 |
| CSV + xz -9 | 0.05 | 0.06 | 0.06 |
| CSV + zstd -19 | 0.05 | 0.06 | 0.05 |
| CSV + zstd --ultra -22 --long=31 | 0.03 | 0.02 | 0.02 |
| Parquet, pyarrow defaults + zstd | 3.97 | 4.48 | 4.76 |
| Parquet, tuned | 0.16 | 0.18 | 0.26 |
| Arrow IPC (Feather v2), zstd default | 3.91 | 4.90 | 5.18 |
| Arrow IPC (Feather v2), tuned | 0.12 | 0.15 | 0.18 |
| DuckDB database file | 3.37 | 2.70 | 3.81 |
| ClickHouse MergeTree, default codec | 5.10 | 3.56 | 4.81 |
| ClickHouse MergeTree, tuned codecs | 0.08 | 0.11 | 0.10 |
| **ColPack** | 0.13 | 0.21 | 0.31 |
| ColPack, 24 threads | 0.65 | 1.00 | 0.88 |

Parquet, Arrow and the CSV codecs include parsing the CSV with pyarrow (single thread, ~0.3 s per 100 MB);
DuckDB and ClickHouse parse it with their own readers. ColPack's pack includes its type inference pass and the check
that every row formats back to its exact text.

**Read the whole month into memory as columns, s**

| Format | 2020-08 | 2023-01 | 2026-11 |
|---|---:|---:|---:|
| CSV + gzip -9 (decompress + parse) | 0.377 | 0.915 | 0.384 |
| CSV + xz -9 (decompress + parse) | 0.675 | 1.489 | 0.678 |
| CSV + zstd -19 (decompress + parse) | 0.468 | 0.944 | 0.345 |
| CSV + zstd -22 --long=31 (decompress + parse) | 0.361 | 0.865 | 0.384 |
| Parquet, pyarrow defaults + zstd | 0.044 | 0.094 | 0.043 |
| Parquet, tuned | 0.053 | 0.099 | 0.051 |
| Arrow IPC (Feather v2), zstd default | 0.064 | 0.125 | 0.044 |
| Arrow IPC (Feather v2), tuned | 0.033 | 0.076 | 0.035 |
| DuckDB database file | 0.100 | 0.294 | 0.156 |
| ClickHouse MergeTree, default codec | 0.039 | 0.111 | 0.036 |
| ClickHouse MergeTree, tuned codecs | 0.033 | 0.062 | 0.028 |
| **ColPack** (library, `colpack-read`) | 0.167 | 0.408 | 0.173 |

**To CSV text, into /dev/null, s** (the decompressor alone; `colpack cat`)

| Format | 2020-08 | 2023-01 | 2026-11 |
|---|---:|---:|---:|
| CSV + gzip -9 (`gzip -dc`) | 0.213 | 0.642 | 0.232 |
| CSV + xz -9 (`xz -dc`) | 0.328 | 0.737 | 0.325 |
| CSV + zstd -19 (`zstd -dc`) | 0.073 | 0.143 | 0.052 |
| CSV + zstd -22 --long=31 | 0.065 | 0.145 | 0.064 |
| **ColPack** (`colpack cat`, 1 CPU) | 0.430 | 0.958 | 0.548 |
| ColPack, 24 threads (`colpack cat`) | 0.091 | 0.154 | 0.109 |

**Read one day** (2020-08-12, 2023-01-18, 2026-11-18: 127,768 / 292,100 / 97,535 ticks), s; in brackets the units
the reader had to decode / the units in the file

| Format | 2020-08 | 2023-01 | 2026-11 | Skips? |
|---|---:|---:|---:|---|
| CSV + gzip / xz / zstd | 0.37 – 0.63 | 0.92 – 1.48 | 0.34 – 0.71 | no: the whole month |
| Parquet, pyarrow defaults + zstd | 0.030 (1/2) | 0.031 (1/5) | 0.025 (1/3) | yes, row groups of 1 Mi rows (statistics) |
| Parquet, tuned | 0.052 | 0.104 | 0.056 | no: one row group per month |
| Arrow IPC (Feather v2), zstd default | 0.064 | 0.140 | 0.049 | no: whole file, then a filter |
| Arrow IPC (Feather v2), tuned | 0.038 | 0.086 | 0.043 | no |
| DuckDB database file | 0.055 (2/16) | 0.058 (3/40) | 0.069 (1/18) | yes, row groups of 122,880 rows (zone maps) |
| ClickHouse MergeTree, default codec | 0.014 (17/226) | 0.023 (37/591) | 0.013 (13/263) | yes, granules of 8,192 rows (primary key) |
| ClickHouse MergeTree, tuned codecs | 0.012 (17/226) | 0.015 (37/591) | 0.011 (13/263) | yes |
| **ColPack** (library) | 0.017 (3/29) | 0.050 (6/74) | 0.026 (3/33) | yes, batches of 65,536 rows (index) |

`colpack cat --from D --to D` (the day as CSV text, the whole process): 0.046 / 0.098 / 0.050 s. Every format
returned the same number of ticks for each day.

## What it says

- **Size**: ColPack is the smallest in all 76 months: 2.13 B/tick, 1.26× smaller than tuned Parquet (2.68) and
  tuned ClickHouse (2.72), 1.5× smaller than tuned Arrow IPC, 1.8× than xz -9, 2× than zstd -19 or default Parquet. It is
  also the only format here besides plain CSV codecs that gives back the CSV byte for byte.
- **Write**: ColPack is slow on one core (0.13 – 0.31 M ticks/s), in the range of the tuned (zstd 22) Parquet and
  Arrow and above tuned ClickHouse, but 15 – 40× slower than the default Parquet / Arrow / DuckDB / ClickHouse writers
  (3 – 5 M ticks/s), whose files are 2 – 3.5× larger. With its 24 threads it packs 0.65 – 1.0 M ticks/s.
- **Read**: ColPack decodes a month into columns 3 – 6.6× slower than Parquet, Arrow IPC and ClickHouse
  (0.17 – 0.41 s against 0.03 – 0.1 s), 1.1 – 1.7× slower than DuckDB, and 2 – 4× faster than any compressed CSV
  (decompress + parse). To CSV text on one core, `colpack cat` is 6 – 10× slower than `zstd -dc`; with 24 threads
  it is 1.1 – 2× slower (0.09 – 0.15 s against 0.05 – 0.15 s).
- **One day**: ColPack skips by its batch index (3 – 6 batches of 29 – 74) and reads a day in 0.017 – 0.050 s.
  ClickHouse is faster (0.011 – 0.023 s, granules of 8,192 rows); default Parquet, skipping by its 1 Mi-row row
  groups, is about as fast (0.025 – 0.031 s: faster on 2023-01 and 2026-11, slower on 2020-08); DuckDB 0.055 –
  0.069 s. Tuned Parquet (one row group) and Arrow IPC read the whole month.

## Settings of each format

Tuning ("tuned" rows) was searched per column on 2020-08, 2023-01 and 2026-11 (`explore.py`, 8.84 M ticks), the
smallest candidate per column summed over the three months; `results/explore.json` has every candidate's bytes.

| Format | Settings |
|---|---|
| CSV + gzip -9 | `gzip -9 -n` |
| CSV + xz -9 | `xz -9 -T1` (preset 9: 64 MiB dictionary) |
| CSV + zstd -19 | `zstd -19 --single-thread` |
| CSV + zstd -22 | `zstd --ultra -22 --long=31 --single-thread`; read with `zstd -dc --long=31` piped into the parser |
| Parquet, defaults | `pq.write_table(t, compression="zstd")`: zstd level 1 (Arrow's default), dictionary on, row groups of 1 Mi rows, 1 MiB / 20,000-row pages, statistics on |
| Parquet, tuned | zstd 22; `date_time` DELTA_BINARY_PACKED, prices and `bid_volume` PLAIN, `ask_volume` dictionary; one row group per month; pages up to 64 MiB (`max_rows_per_page` 2²⁴). BYTE_STREAM_SPLIT was tried on every column and lost to PLAIN at every zstd level (3 – 4× larger on prices); dictionaries lost on all columns but `ask_volume`; pyarrow's default 20,000-row page cap cost ~8% (14% on prices) |
| Arrow IPC, default | `feather.write_feather(t, compression="zstd")`: V2, zstd level 1 (Arrow's default), 64 Ki-row record batches |
| Arrow IPC, tuned | zstd 22, record batches of 1 Mi rows |
| DuckDB | DuckDB 2.0.1 defaults (storage version v2.0.0+, automatic compression: BitPacking for the time, ALP for prices, ALP or RLE for volumes); `CREATE TABLE t AS SELECT * FROM read_csv(...)` with `date_time TIMESTAMP_MS`, doubles; then `CHECKPOINT`; file size. Storage versions v1.0.0 … latest gave the same bytes. One file for all months: the months inserted one after another into one table |
| ClickHouse, default | MergeTree `ORDER BY date_time`, no codecs: the default compression is LZ4 for parts below ~100 MiB uncompressed (39 months) and ZSTD(3) above (37 months) |
| ClickHouse, tuned | `date_time DateTime64(3,'UTC') CODEC(Delta, T64, ZSTD(22))`, prices `Float64 CODEC(Delta, ZSTD(22))`, volumes `Float64 CODEC(ZSTD(22))`. Also tried: DoubleDelta (+ZSTD), Gorilla (+ZSTD), FPC (+ZSTD), plain ZSTD(3/22), LZ4, T64 and GCD (volumes as Int64: GCD+ZSTD(22) would save ~1.5%, not used: values kept as Float64). One part per month (insert blocks squashed), `bytes_on_disk` of the active part (data, marks, primary index, checksums) |
| ColPack | `colpack pack` defaults (65,536-row batches, every candidate coder per column, zstd 15); the volumes are kept as int64 (inferred from the CSV) |

All formats keep `date_time` as int64 milliseconds (UTC) and the four other columns as float64 (ColPack: volumes
int64, compared as float64), nullable. ClickHouse parses with `precise_float_parsing=1`.

## Machine and versions

Windows 11, Intel Core Ultra 7 270K Plus (24 cores: 8 P + 16 E), Docker Desktop 29.8.1 with the WSL2 backend (Linux
5.15.167.4, 24 vCPUs, 15.7 GB). Image: Debian 13 (python:3.13-slim-trixie), Python 3.13.18, pyarrow 26.0.1,
DuckDB 2.0.1, NumPy 2.5.5, ClickHouse 26.11.10.7 (`clickhouse local`), zstd 1.5.7, xz 5.8.1, gzip 1.13, ColPack
(`colpack` 0.1.0, commit 27ad5b1, NativeAOT linux-x64 built in mcr.microsoft.com/dotnet/sdk:8.0).

## Caveats

- **Values, not text**: only ColPack and the CSV codecs give back the CSV byte for byte; Parquet, Arrow, DuckDB and
  ClickHouse keep the values (e.g. `1.077` and `1.07700` would be the same double). ColPack pays for its exact text
  in its column choice but still is the smallest.
- **Times**: in-process times for pyarrow, DuckDB and `colpack-read` (no interpreter start or imports); ClickHouse:
  the query times `clickhouse local --time` reports (its process start, ~0.1 s, left out); `colpack`, `gzip`, `xz`,
  `zstd`: the whole process. `colpack-read` as a whole process takes 0.18 / 0.42 / 0.18 s (read) and 0.03 / 0.05 /
  0.03 s (one day).
- **"Read into memory"**: pyarrow and DuckDB materialize the whole month as Arrow columns (DuckDB through its Arrow
  export, which costs part of its time); ClickHouse decodes every column block by block into `FORMAT Null` without
  keeping the whole month; ColPack decodes every batch and copies it into whole arrays. The CSV rows parse with
  pyarrow's CSV reader in the same process (gzip and zstd through pyarrow's streams, xz through Python's `lzma`).
- **One vCPU of a hybrid CPU**: the WSL2 VM's vCPUs are not bound to physical cores, so a pinned run may land on a
  P- or an E-core; within the 3 runs the spread was mostly under 10%, but between runs of the same command it reached
  ~40% for times under 0.1 s. One outlier was rerun: Arrow tuned, 2023-01, first run gave 1.3 s for one day
  against 0.13 s for the whole month; the rerun gave 0.086 s (`results/speed-first.json` keeps the first run).
- **One file per month**: Parquet, Arrow, DuckDB and ClickHouse sizes are per month files summed, as ColPack's. One
  DuckDB file for all months was 1% smaller; one ClickHouse table partitioned by month would be the same parts.
- **Tuning on 3 months**: the tuned settings were chosen on 3 of the 76 months and applied unchanged to all; per-month
  tuning could gain a little more. zstd 22 makes the tuned writers slow; zstd 19 costs Parquet ~0.6% more bytes.
- ColPack's single-core pack here (0.13 – 0.31 M ticks/s) is slower than the README's 0.75 M ticks/s, which is
  24 threads on Windows; with 24 threads here: 0.65 – 1.0 M ticks/s.
