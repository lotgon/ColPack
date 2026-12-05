"""The formats of the comparison: how each one writes a month's CSV, reads it back into columns, and reads one day.

Every function works on paths inside the benchmark container. Library operations (pyarrow, DuckDB) are timed in
process; command line tools (gzip, xz, zstd, colpack, clickhouse local) as the wall time of their process, except
ClickHouse, whose queries are timed by `clickhouse local --time` (the process start, ~0.1 s, is left out, as the
Python import of pyarrow or duckdb is).

Values compared everywhere: date_time as int64 milliseconds (UTC), the four other columns as float64, empty cells as
nulls. See column_digests.
"""

import hashlib
import lzma
import os
import shutil
import subprocess
import time

import numpy as np
import pyarrow as pa
import pyarrow.compute as pc
import pyarrow.csv as pacsv
import pyarrow.feather as feather
import pyarrow.parquet as pq

COLUMNS = ["date_time", "bid_price", "bid_volume", "ask_price", "ask_volume"]
TYPES = {"date_time": pa.timestamp("ms"), "bid_price": pa.float64(), "bid_volume": pa.float64(),
         "ask_price": pa.float64(), "ask_volume": pa.float64()}

# ---------------------------------------------------------------------------------------------------------------
# Settings of every format (RESULTS.md quotes these).

PARQUET_DEFAULT = dict(compression="zstd")  # everything else pyarrow's default

# Chosen by explore.py on 2020-08, 2023-01 and 2026-11 (results/explore.json): per column the smallest candidate.
# BYTE_STREAM_SPLIT was tried for every column and lost to PLAIN at zstd 19-22; dictionaries lost except on
# ask_volume. Pages bounded by bytes only (pyarrow's default also caps a page at 20,000 rows).
PARQUET_TUNED = dict(
    compression="zstd",
    compression_level=22,
    use_dictionary=["ask_volume"],
    column_encoding={"date_time": "DELTA_BINARY_PACKED", "bid_price": "PLAIN", "bid_volume": "PLAIN",
                     "ask_price": "PLAIN"},
    row_group_size=16 * 1024 * 1024,  # the whole month in one row group
    data_page_size=64 * 1024 * 1024,
    max_rows_per_page=1 << 24,
    write_statistics=True,
)

FEATHER_DEFAULT = dict(compression="zstd")  # V2, default level, 64Ki-row record batches
# Chosen by explore.py: level 22, 1Mi-row record batches (a whole month in one batch is no smaller).
FEATHER_TUNED = dict(compression="zstd", compression_level=22, chunksize=1024 * 1024)

CH_TYPES = ["DateTime64(3, 'UTC')", "Float64", "Float64", "Float64", "Float64"]
CH_DEFAULT_CODECS = ["", "", "", "", ""]  # the server default, LZ4
# Chosen by explore.py (the smallest per column on the three months).
CH_TUNED_CODECS = ["CODEC(Delta, T64, ZSTD(22))", "CODEC(Delta, ZSTD(22))", "CODEC(ZSTD(22))",
                   "CODEC(Delta, ZSTD(22))", "CODEC(ZSTD(22))"]

# One CPU's worth of threads in every library.
CH_SINGLE = ("max_threads=1, max_insert_threads=1, input_format_parallel_parsing=0, "
             "output_format_parallel_formatting=0")
# One part per month: blocks squashed up to the whole month before the insert writes them.
CH_ONE_PART = ("max_insert_block_size=100000000, min_insert_block_size_rows=1000000000, "
               "min_insert_block_size_bytes=100000000000")


def single_thread():
    pa.set_cpu_count(1)
    pa.set_io_thread_count(1)


# ---------------------------------------------------------------------------------------------------------------
# CSV parsing and checksums.

def parse_csv(source) -> pa.Table:
    """The month's CSV (a path, a pyarrow stream or a file object) as a table, single-threaded."""
    return pacsv.read_csv(
        source,
        read_options=pacsv.ReadOptions(use_threads=False, block_size=1 << 24),
        parse_options=pacsv.ParseOptions(delimiter=";"),
        convert_options=pacsv.ConvertOptions(column_types=TYPES, null_values=[""], strings_can_be_null=True,
                                             include_columns=COLUMNS))


def _numpy_columns(table: pa.Table):
    """(values, null count) per column: int64 ms for date_time, float64 for the rest; nulls as 0."""
    out = []
    for i, name in enumerate(COLUMNS):
        col = table.column(name)
        col = col.combine_chunks() if isinstance(col, pa.ChunkedArray) else col
        if i == 0:
            if pa.types.is_timestamp(col.type) and col.type.unit != "ms":
                col = col.cast(pa.timestamp("ms", tz=col.type.tz))
            col = col.view(pa.int64()) if pa.types.is_timestamp(col.type) else col.cast(pa.int64())
            fill, dtype = 0, "<i8"
        else:
            col = col.cast(pa.float64())
            fill, dtype = 0.0, "<f8"
        nulls = col.null_count
        values = col.fill_null(fill).to_numpy(zero_copy_only=False).astype(dtype, copy=False)
        out.append((values, nulls))
    return out


def column_digests(table: pa.Table, sort_rows: bool = False) -> dict:
    """Row count, and per column the SHA-256 of its 8-byte little-endian values in row order and its null count.
    sort_rows sorts the rows by all columns first (for a store that keeps rows in sorting key order)."""
    cols = _numpy_columns(table)
    if sort_rows:
        keys = [c[0].view("<i8") for c in cols]
        order = np.lexsort(keys[::-1])
        cols = [(v[order], n) for v, n in cols]
    return {"rows": table.num_rows,
            "sha256": [hashlib.sha256(v.tobytes()).hexdigest() for v, _ in cols],
            "nulls": [n for _, n in cols]}


def day_filter(table: pa.Table, start_ms: int, end_ms: int) -> pa.Table:
    t = table.column("date_time").cast(pa.int64())
    return table.filter(pc.and_(pc.greater_equal(t, start_ms), pc.less(t, end_ms)))


def ts(ms: int) -> pa.Scalar:
    return pa.scalar(ms, type=pa.timestamp("ms"))


# ---------------------------------------------------------------------------------------------------------------
# Command line helpers.

def run(cmd, stdout=None, stdin=None, env=None):
    """Runs a command; returns its wall time in seconds."""
    t0 = time.perf_counter()
    subprocess.run(cmd, stdout=stdout, stdin=stdin, check=True, env=env)
    return time.perf_counter() - t0


def run_to_file(cmd, out_path):
    with open(out_path, "wb") as f:
        return run(cmd, stdout=f)


def run_to_null(cmd, env=None):
    with open(os.devnull, "wb") as f:
        return run(cmd, stdout=f, env=env)


# ---------------------------------------------------------------------------------------------------------------
# CSV + a general-purpose compressor. The file is the CSV's bytes; reading = decompress + parse.

CSV_CODECS = {
    "csv-gzip9": (["gzip", "-9", "-n", "-c"], ["gzip", "-dc"], "gzip"),
    "csv-xz9": (["xz", "-9", "-T1", "-c"], ["xz", "-dc", "-T1"], "xz"),
    "csv-zstd19": (["zstd", "-19", "--single-thread", "-q", "-c"], ["zstd", "-dc", "-q"], "zstd"),
    "csv-zstd22": (["zstd", "--ultra", "-22", "--long=31", "--single-thread", "-q", "-c"],
                   ["zstd", "-dc", "-q", "--long=31"], None),
}


def csv_write(fmt, csv_path, out_path):
    return {"write_s": run_to_file(CSV_CODECS[fmt][0] + [csv_path], out_path)}


def csv_read(fmt, path) -> tuple:
    """Decompress + parse in this process (single thread), or through a decompressor process for zstd --long=31,
    which pyarrow's zstd stream (window limit 2^27) cannot decode."""
    kind = CSV_CODECS[fmt][2]
    t0 = time.perf_counter()
    if kind in ("gzip", "zstd"):
        with pa.input_stream(path, compression=kind, buffer_size=1 << 20) as s:
            table = parse_csv(s)
    elif kind == "xz":
        with lzma.open(path, "rb") as s:
            table = parse_csv(s)
    else:
        p = subprocess.Popen(CSV_CODECS[fmt][1] + [path], stdout=subprocess.PIPE)
        table = parse_csv(p.stdout)
        p.wait()
    return table, time.perf_counter() - t0


def csv_decompress(fmt, path):
    """The decompressor alone, its output (the CSV text) to /dev/null."""
    return run_to_null(CSV_CODECS[fmt][1] + [path])


def csv_unpack_equal(fmt, path, csv_path) -> bool:
    p = subprocess.Popen(CSV_CODECS[fmt][1] + [path], stdout=subprocess.PIPE)
    r = subprocess.run(["cmp", "-s", "-", csv_path], stdin=p.stdout)
    p.wait()
    return r.returncode == 0 and p.returncode == 0


# ---------------------------------------------------------------------------------------------------------------
# Parquet and Arrow IPC (Feather v2) through pyarrow.

def parquet_write(csv_path, out_path, opts):
    t0 = time.perf_counter()
    table = parse_csv(csv_path)
    t1 = time.perf_counter()
    pq.write_table(table, out_path, **opts)
    t2 = time.perf_counter()
    return {"write_s": t2 - t0, "parse_s": t1 - t0, "encode_s": t2 - t1}


def parquet_read(path):
    t0 = time.perf_counter()
    table = pq.read_table(path, use_threads=False, pre_buffer=False)
    return table, time.perf_counter() - t0


def parquet_day(path, start_ms, end_ms):
    t0 = time.perf_counter()
    table = pq.read_table(path, use_threads=False, pre_buffer=False,
                          filters=[("date_time", ">=", ts(start_ms)), ("date_time", "<", ts(end_ms))])
    elapsed = time.perf_counter() - t0
    md = pq.ParquetFile(path).metadata
    hit = 0
    for i in range(md.num_row_groups):
        st = md.row_group(i).column(0).statistics
        lo, hi = st.min, st.max
        lo = lo.timestamp() * 1000 if hasattr(lo, "timestamp") else lo
        hi = hi.timestamp() * 1000 if hasattr(hi, "timestamp") else hi
        if hi >= start_ms and lo < end_ms:
            hit += 1
    return table, elapsed, {"units": "row groups", "read": hit, "total": md.num_row_groups}


def feather_write(csv_path, out_path, opts):
    t0 = time.perf_counter()
    table = parse_csv(csv_path)
    t1 = time.perf_counter()
    feather.write_feather(table, out_path, **opts)
    t2 = time.perf_counter()
    return {"write_s": t2 - t0, "parse_s": t1 - t0, "encode_s": t2 - t1}


def feather_read(path):
    t0 = time.perf_counter()
    table = feather.read_table(path, use_threads=False, memory_map=False)
    return table, time.perf_counter() - t0


# ---------------------------------------------------------------------------------------------------------------
# DuckDB: a database file per month, written by DuckDB's own CSV reader, compression left to DuckDB.

DUCK_CSV = ("read_csv('{path}', delim=';', header=true, nullstr='', "
            "columns={{'date_time': 'TIMESTAMP_MS', 'bid_price': 'DOUBLE', 'bid_volume': 'DOUBLE', "
            "'ask_price': 'DOUBLE', 'ask_volume': 'DOUBLE'}})")


def duck_connect(path, read_only=False):
    import duckdb
    con = duckdb.connect(path, read_only=read_only, config={"threads": 1, "memory_limit": "2GB"})
    return con


def duckdb_write(csv_path, out_path):
    for p in (out_path, out_path + ".wal"):
        if os.path.exists(p):
            os.remove(p)
    t0 = time.perf_counter()
    con = duck_connect(out_path)
    con.execute(f"CREATE TABLE t AS SELECT * FROM {DUCK_CSV.format(path=csv_path)}")
    con.execute("CHECKPOINT")
    con.close()
    return {"write_s": time.perf_counter() - t0}


def duckdb_read(path):
    t0 = time.perf_counter()
    con = duck_connect(path, read_only=True)
    table = con.sql("SELECT * FROM t").to_arrow_table()
    con.close()
    return table, time.perf_counter() - t0


def duckdb_day(path, start_ms, end_ms):
    t0 = time.perf_counter()
    con = duck_connect(path, read_only=True)
    lo, hi = ts(start_ms).as_py().isoformat(sep=" "), ts(end_ms).as_py().isoformat(sep=" ")
    table = con.sql(f"SELECT * FROM t WHERE date_time >= TIMESTAMP_MS '{lo}' "
                    f"AND date_time < TIMESTAMP_MS '{hi}'").to_arrow_table()
    elapsed = time.perf_counter() - t0
    # Row groups whose zone map (min/max of date_time) meets the day: what the scan cannot skip.
    segs = con.execute("SELECT row_group_id, stats FROM pragma_storage_info('t') "
                       "WHERE column_name = 'date_time' AND segment_type <> 'VALIDITY'").fetchall()
    con.close()
    groups = {}
    for rg, st in segs:
        lo, hi = st["min"], st["max"]
        g = groups.setdefault(rg, [lo, hi])
        g[0], g[1] = min(g[0], lo), max(g[1], hi)
    start, end = ts(start_ms).as_py(), ts(end_ms).as_py()
    hit = sum(1 for lo, hi in groups.values() if hi >= start and lo < end)
    return table, elapsed, {"units": "row groups (122,880 rows)", "read": hit, "total": len(groups)}


def duckdb_compression(path):
    con = duck_connect(path, read_only=True)
    rows = con.execute("SELECT column_name, compression, count(*) FROM pragma_storage_info('t') "
                       "WHERE segment_type <> 'VALIDITY' GROUP BY ALL ORDER BY ALL").fetchall()
    con.close()
    return [list(r) for r in rows]


# ---------------------------------------------------------------------------------------------------------------
# ClickHouse MergeTree through clickhouse local: a data directory per month, one part, ORDER BY date_time.

def ch_query(path, sql, fmt_null=False):
    """Runs queries (separated by ';') with --time; returns (stdout, [query seconds])."""
    r = subprocess.run(["clickhouse", "local", "--path", path, "--time", "-n", "-q", sql],
                       capture_output=True, check=False)
    if r.returncode != 0:
        raise RuntimeError(r.stderr.decode(errors="replace")[-2000:])
    times = [float(x) for x in r.stderr.decode().split() if _is_float(x)]
    return r.stdout, times


def _is_float(s):
    try:
        float(s)
        return True
    except ValueError:
        return False


def ch_structure():
    """The file() structure argument: the plain column list, quotes escaped for the string literal."""
    return ", ".join(f"{n} {t}" for n, t in zip(COLUMNS, CH_TYPES)).replace("'", "\\'")


def ch_schema(codecs):
    return ", ".join(f"{n} {t} {c}".strip() for n, t, c in zip(COLUMNS, CH_TYPES, codecs))


def clickhouse_write(csv_path, out_dir, codecs):
    if os.path.exists(out_dir):
        shutil.rmtree(out_dir)
    os.makedirs(out_dir)
    plain = ch_structure()
    sql = (f"CREATE TABLE t ({ch_schema(codecs)}) ENGINE = MergeTree ORDER BY date_time; "
           f"INSERT INTO t SELECT * FROM file('{csv_path}', CSVWithNames, '{plain}') "
           f"SETTINGS format_csv_delimiter=';', precise_float_parsing=1, {CH_SINGLE}, {CH_ONE_PART}")
    _, times = ch_query(out_dir, sql)
    return {"write_s": sum(times)}


def clickhouse_size(out_dir):
    out, _ = ch_query(out_dir, "SELECT count(), sum(rows), sum(bytes_on_disk), sum(data_compressed_bytes), "
                               "sum(data_uncompressed_bytes), any(default_compression_codec) FROM system.parts WHERE table = 't' AND active "
                               "FORMAT TSV")
    fields = out.decode().strip().split("\t")
    parts, rows, on_disk, compressed, uncompressed = [int(x) for x in fields[:5]]
    return {"parts": parts, "rows": rows, "bytes": on_disk, "data_compressed_bytes": compressed,
            "data_uncompressed_bytes": uncompressed, "default_codec": fields[5]}


def clickhouse_read(out_dir):
    """Every column of every row decompressed into blocks (FORMAT Null): the query time."""
    _, times = ch_query(out_dir, f"SELECT * FROM t FORMAT Null SETTINGS {CH_SINGLE}")
    return times[-1]


def clickhouse_day(out_dir, start_ms, end_ms):
    cond = (f"date_time >= fromUnixTimestamp64Milli({start_ms}, 'UTC') AND "
            f"date_time < fromUnixTimestamp64Milli({end_ms}, 'UTC')")
    _, times = ch_query(out_dir, f"SELECT * FROM t WHERE {cond} FORMAT Null SETTINGS {CH_SINGLE}")
    out, _ = ch_query(out_dir, f"EXPLAIN indexes = 1 SELECT * FROM t WHERE {cond}")
    text = out.decode()
    granules = [line.strip() for line in text.splitlines() if "Granules:" in line]
    sel, total = None, None
    if granules:
        # The primary key line: "Granules: 12/400"
        g = granules[-1].split("Granules:")[1].strip().split("/")
        sel, total = int(g[0]), int(g[1])
    return times[-1], {"units": "granules (8,192 rows)", "read": sel, "total": total}


def clickhouse_table(out_dir, where=""):
    """The rows read back as Arrow (for the checks)."""
    import pyarrow.ipc as ipc
    out, _ = ch_query(out_dir, f"SELECT * FROM t {where} FORMAT ArrowStream SETTINGS {CH_SINGLE}")
    return ipc.open_stream(pa.BufferReader(out)).read_all()


# ---------------------------------------------------------------------------------------------------------------
# ColPack: the CLI packs; the library reads into columns (colpack-read, NativeAOT, single-threaded).

def colpack_env(threads):
    env = dict(os.environ)
    if threads:
        env["DOTNET_PROCESSOR_COUNT"] = str(threads)
    return env


def colpack_write(csv_path, out_path, threads=1):
    if os.path.exists(out_path):
        os.remove(out_path)
    t0 = time.perf_counter()
    subprocess.run(["colpack", "pack", csv_path, "-o", out_path], check=True, capture_output=True,
                   env=colpack_env(threads))
    return {"write_s": time.perf_counter() - t0}


def colpack_read(path, start_ms=None, end_ms=None, checksum=True):
    import json
    cmd = ["colpack-read", path]
    if start_ms is not None:
        cmd += ["--from", str(start_ms), "--to", str(end_ms)]
    if not checksum:
        cmd += ["--no-checksum"]
    t0 = time.perf_counter()
    r = subprocess.run(cmd, check=True, capture_output=True, env=colpack_env(1))
    wall = time.perf_counter() - t0
    res = json.loads(r.stdout)
    res["wall_s"] = wall
    return res


def colpack_cat(path, threads=1, day=None):
    cmd = ["colpack", "cat", path]
    if day:
        cmd += ["--from", day, "--to", day]
    return run_to_null(cmd, env=colpack_env(threads))


def colpack_unpack_equal(path, csv_path) -> bool:
    p = subprocess.Popen(["colpack", "unpack", path], stdout=subprocess.PIPE)
    r = subprocess.run(["cmp", "-s", "-", csv_path], stdin=p.stdout)
    p.wait()
    return r.returncode == 0 and p.returncode == 0
