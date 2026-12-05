# ColPack against other storage formats

Sizes, write and read speeds of ColPack and of the common ways to keep tick data (CSV + gzip/xz/zstd, Parquet,
Arrow IPC, DuckDB, ClickHouse MergeTree) on the 76 months of EURCHF ticks. The results are in
[RESULTS.md](RESULTS.md); the raw numbers in `results/`.

Every tool runs in one Linux image (Docker), so every format is timed on the same OS, from files on a Docker
volume (ext4 inside the Docker VM, in the page cache when timed).

## Files

| File | What it does |
|---|---|
| `Dockerfile` | The image: Python + pyarrow + DuckDB, ClickHouse (`clickhouse local`), zstd/xz/gzip, and ColPack's `colpack` and `colpack-read` built NativeAOT for linux-x64 from this repository. |
| `Dockerfile.dockerignore` | Keeps the build context to the sources it needs. |
| `colpack-read/` | A small C# tool over the ColPack library: reads a `.colpack` file (or the batches of a time range) into whole in-memory columns, single-threaded; prints the time and the column checksums. |
| `formats.py` | Every format: its exact settings, how it writes a month, reads it back, reads one day; the value checksums. |
| `explore.py` | The search behind the "tuned" settings of Parquet, Arrow IPC and ClickHouse (per column, the smallest candidate). |
| `sizes.py` | All 76 months: the size of every format, each checked lossless (values; CSV byte for byte where the format keeps the text). |
| `speed.py`, `op.py` | Three months: write, read and one-day read, the median of 3 runs, each run a fresh process pinned to one CPU. |
| `duckdb_one_file.py` | One DuckDB file holding all months, from the month files `sizes.py --keep-duckdb` keeps. |
| `colpack_columns.py` | Bytes per column of `.colpack` files (from the batch directories), for the per-column table. |
| `versions.sh` | Every tool's version and the machine, as the container sees them. |
| `report.py` | The Markdown tables of RESULTS.md from `results/`. |
| `run-docker.sh` | Runs a command in the image with the data (read-only), the work volume and this folder mounted. |

## Running it

From Git Bash (or any shell with Docker; the data folder is mounted read-only):

```bash
cd <ColPack repository>
docker build -f bench/compare/Dockerfile -t colpack-compare .
docker volume create colpack-bench-work
cd bench/compare
export DATA="C:/project/gitea_local/FinancialFigures/ForexTest/Quotes/Ticks/EURCHF"   # *.csv.zst, one per month

# 1. Tuning search on three months (about 45 min; writes results/explore.json).
#    explore.py --only=parquet|feather|clickhouse redoes one section.
./run-docker.sh sh -c 'mkdir -p /work/csv && for m in 2020-08 2023-01 2026-11; do
  zstd -q -dc "/data/EURCHF ticks $m.csv.zst" > /work/csv/$m.csv; done'
./run-docker.sh python3 explore.py /work/csv /work results/explore.json 2020-08 2023-01 2026-11

# 2. Sizes of all months (months in parallel, every tool single-threaded; about 1.5 hours),
#    then zstd --ultra -22 --long=31 in a pass of its own (~1 GB of memory per process; about 1 hour).
./run-docker.sh python3 sizes.py /data /work results --workers 10 --keep-duckdb /work/duckdb-months
./run-docker.sh python3 sizes.py /data /work results --workers 4 --formats csv-zstd22
./run-docker.sh python3 duckdb_one_file.py /work/duckdb-months /work/all.duckdb results/duckdb_one_file.json

# 3. Speeds on three months, nothing else running on the machine (about 1 hour).
./run-docker.sh python3 speed.py /data /work results/speed.json

# 4. Versions and tables.
./run-docker.sh sh versions.sh > results/versions.txt
./run-docker.sh python3 report.py results > results/tables.md
./run-docker.sh python3 colpack_columns.py "/data/EURCHF ticks 2023-01.colpack"   # ColPack bytes per column

docker volume rm colpack-bench-work   # the work files (decompressed CSVs, outputs)
```

`sizes.py` and `speed.py` resume: a month and format already in `results/` is skipped (`--force` redoes it).
`--months` and `--formats` pick a subset.
