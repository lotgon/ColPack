"""Sizes of every format for every month, with a lossless check of each.

    python3 sizes.py <data dir> <work dir> <results dir> [--workers N] [--formats a,b] [--months m1,m2] [--force]

Per month (months run in parallel, every tool in a worker single-threaded): the .csv.zst is decompressed into the
work dir, parsed once as the reference values, then each format writes the month, its bytes are recorded, the
values are read back and compared with the reference (row count, per column SHA-256 and null count), and the
output is deleted. CSV codecs and ColPack are also checked byte for byte against the CSV. One JSON per month in
<results dir>/sizes/<month>.json; formats already there are skipped unless --force.
"""

import argparse
import glob
import json
import os
import re
import shutil
import subprocess
import time
from concurrent.futures import ProcessPoolExecutor, as_completed

import formats as F

ALL = ["csv-gzip9", "csv-xz9", "csv-zstd19", "csv-zstd22", "parquet-default", "parquet-tuned", "feather-default",
       "feather-tuned", "duckdb", "clickhouse-default", "clickhouse-tuned", "colpack"]
DEFAULT = [f for f in ALL if f != "csv-zstd22"]  # zstd -22 --long=31 needs ~1 GB per process: its own pass


def measure(fmt, csv_path, work, table, ref, ref_sorted, keep_dir):
    out = os.path.join(work, "out-" + fmt)
    r = {}
    t0 = time.perf_counter()
    if fmt.startswith("csv-"):
        F.csv_write(fmt, csv_path, out)
        r["bytes"] = os.path.getsize(out)
        r["byte_exact"] = F.csv_unpack_equal(fmt, out, csv_path)
        r["values_equal"] = r["byte_exact"]
    elif fmt.startswith("parquet-"):
        opts = F.PARQUET_DEFAULT if fmt == "parquet-default" else F.PARQUET_TUNED
        F.pq.write_table(table, out, **opts)
        r["bytes"] = os.path.getsize(out)
        r["row_groups"] = F.pq.ParquetFile(out).metadata.num_row_groups
        back, _ = F.parquet_read(out)
        r["values_equal"] = F.column_digests(back) == ref
    elif fmt.startswith("feather-"):
        opts = F.FEATHER_DEFAULT if fmt == "feather-default" else F.FEATHER_TUNED
        F.feather.write_feather(table, out, **opts)
        r["bytes"] = os.path.getsize(out)
        back, _ = F.feather_read(out)
        r["values_equal"] = F.column_digests(back) == ref
    elif fmt == "duckdb":
        F.duckdb_write(csv_path, out)
        r["bytes"] = os.path.getsize(out)
        r["compression"] = F.duckdb_compression(out)
        back, _ = F.duckdb_read(out)
        r["values_equal"] = F.column_digests(back) == ref
        if keep_dir:  # kept for the one-file-for-all-months measurement
            shutil.copy(out, os.path.join(keep_dir, os.path.basename(work) + ".duckdb"))
    elif fmt.startswith("clickhouse-"):
        codecs = F.CH_DEFAULT_CODECS if fmt == "clickhouse-default" else F.CH_TUNED_CODECS
        F.clickhouse_write(csv_path, out, codecs)
        info = F.clickhouse_size(out)
        r.update(info)
        back = F.clickhouse_table(out)
        # MergeTree keeps rows in ORDER BY date_time order, ties in any order: compare as sorted multisets.
        r["values_equal"] = F.column_digests(back, sort_rows=True) == ref_sorted
        r["row_order_kept"] = F.column_digests(back) == ref
    elif fmt == "colpack":
        F.colpack_write(csv_path, out, threads=1)
        r["bytes"] = os.path.getsize(out)
        back = F.colpack_read(out)
        r["values_equal"] = {k: back[k] for k in ("sha256", "nulls")} == {k: ref[k] for k in ("sha256", "nulls")} \
            and back["rows"] == ref["rows"]
        r["byte_exact"] = F.colpack_unpack_equal(out, csv_path)
        r["batches"] = back["batches_total"]
    r["seconds"] = round(time.perf_counter() - t0, 3)
    if os.path.isdir(out):
        shutil.rmtree(out)
    elif os.path.exists(out):
        os.remove(out)
    return r


def month_job(month, data_dir, work_root, results_dir, fmts, keep_dir):
    F.single_thread()
    path = os.path.join(results_dir, "sizes", month + ".json")
    res = json.load(open(path)) if os.path.exists(path) else {"month": month, "formats": {}}
    todo = [f for f in fmts if f not in res["formats"]]
    if not todo:
        return month, "skipped"
    work = os.path.join(work_root, month)
    os.makedirs(work, exist_ok=True)
    csv_path = os.path.join(work, month + ".csv")
    with open(csv_path, "wb") as f:
        subprocess.run(["zstd", "-q", "-dc", os.path.join(data_dir, f"EURCHF ticks {month}.csv.zst")], stdout=f,
                       check=True)
    table = F.parse_csv(csv_path)
    ref = F.column_digests(table)
    ref_sorted = F.column_digests(table, sort_rows=True)
    res["rows"] = table.num_rows
    res["csv_bytes"] = os.path.getsize(csv_path)
    res["csv_zst_bytes_given"] = os.path.getsize(os.path.join(data_dir, f"EURCHF ticks {month}.csv.zst"))
    res["nulls"] = ref["nulls"]
    t = table.column("date_time").cast(F.pa.int64()).to_numpy()
    res["time_sorted"] = bool((t[1:] >= t[:-1]).all())
    res["time_duplicates"] = int((t[1:] == t[:-1]).sum())
    for fmt in todo:
        res["formats"][fmt] = measure(fmt, csv_path, work, table, ref, ref_sorted, keep_dir)
        tmp = path + ".tmp"
        with open(tmp, "w") as f:
            json.dump(res, f, indent=1)
        os.replace(tmp, path)
    shutil.rmtree(work)
    bad = [f for f in todo if not res["formats"][f].get("values_equal")]
    return month, "ok" if not bad else f"VALUES DIFFER: {bad}"


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("data_dir")
    ap.add_argument("work_dir")
    ap.add_argument("results_dir")
    ap.add_argument("--workers", type=int, default=8)
    ap.add_argument("--formats", default=",".join(DEFAULT))
    ap.add_argument("--months", default="")
    ap.add_argument("--force", action="store_true")
    ap.add_argument("--keep-duckdb", default="", help="folder to keep each month's DuckDB file in")
    a = ap.parse_args()
    fmts = a.formats.split(",")
    months = a.months.split(",") if a.months else sorted(
        re.search(r"(\d{4}-\d{2})", os.path.basename(p)).group(1)
        for p in glob.glob(os.path.join(a.data_dir, "EURCHF ticks *.csv.zst")))
    os.makedirs(os.path.join(a.results_dir, "sizes"), exist_ok=True)
    if a.force:
        for m in months:
            p = os.path.join(a.results_dir, "sizes", m + ".json")
            if os.path.exists(p):
                res = json.load(open(p))
                for f in fmts:
                    res["formats"].pop(f, None)
                json.dump(res, open(p, "w"), indent=1)
    if a.keep_duckdb:
        os.makedirs(a.keep_duckdb, exist_ok=True)
    work_root = os.path.join(a.work_dir, "sizes")
    t0 = time.time()
    with ProcessPoolExecutor(a.workers) as ex:
        futs = [ex.submit(month_job, m, a.data_dir, work_root, a.results_dir, fmts, a.keep_duckdb) for m in months]
        for fut in as_completed(futs):
            m, status = fut.result()
            print(f"{time.time() - t0:8.0f} s  {m}  {status}", flush=True)


if __name__ == "__main__":
    main()
