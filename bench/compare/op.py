"""One timed operation of one format, in a fresh process; prints one JSON line.

    python3 op.py write  <format> <csv> <out>
    python3 op.py read   <format> <out>
    python3 op.py day    <format> <out> <start ms> <end ms> <yyyy-mm-dd>
    python3 op.py tocsv  <format> <out>          (CSV codecs and ColPack: the CSV text to /dev/null)

speed.py runs it pinned to one CPU (taskset). Times exclude the interpreter start and the imports.
"""

import json
import sys

import formats as F

THREADS = {"colpack-mt": None}  # None: every CPU the process may use (the default of colpack)


def main():
    op, fmt, *args = sys.argv[1:]
    F.single_thread()
    base = "colpack" if fmt.startswith("colpack") else fmt
    threads = THREADS.get(fmt, 1)
    r = {}
    if op == "write":
        csv_path, out = args
        if base.startswith("csv-"):
            r = F.csv_write(base, csv_path, out)
        elif base == "parquet-default":
            r = F.parquet_write(csv_path, out, F.PARQUET_DEFAULT)
        elif base == "parquet-tuned":
            r = F.parquet_write(csv_path, out, F.PARQUET_TUNED)
        elif base == "feather-default":
            r = F.feather_write(csv_path, out, F.FEATHER_DEFAULT)
        elif base == "feather-tuned":
            r = F.feather_write(csv_path, out, F.FEATHER_TUNED)
        elif base == "duckdb":
            r = F.duckdb_write(csv_path, out)
        elif base == "clickhouse-default":
            r = F.clickhouse_write(csv_path, out, F.CH_DEFAULT_CODECS)
        elif base == "clickhouse-tuned":
            r = F.clickhouse_write(csv_path, out, F.CH_TUNED_CODECS)
        elif base == "colpack":
            r = F.colpack_write(csv_path, out, threads=threads)
    elif op == "read":
        (out,) = args
        table = None
        if base.startswith("csv-"):
            table, s = F.csv_read(base, out)
        elif base.startswith("parquet-"):
            table, s = F.parquet_read(out)
        elif base.startswith("feather-"):
            table, s = F.feather_read(out)
        elif base == "duckdb":
            table, s = F.duckdb_read(out)
        elif base.startswith("clickhouse-"):
            s = F.clickhouse_read(out)
        elif base == "colpack":
            res = F.colpack_read(out, checksum=False)
            s, r["rows"], r["wall_s"] = res["read_s"], res["rows"], res["wall_s"]
        r["read_s"] = s
        if table is not None:
            r["rows"] = table.num_rows
    elif op == "day":
        out, start_ms, end_ms, day = args
        start_ms, end_ms = int(start_ms), int(end_ms)
        table, skip = None, {"units": "whole file", "read": 1, "total": 1}
        if base.startswith("csv-"):
            table, s = F.csv_read(base, out)
            table = F.day_filter(table, start_ms, end_ms)
        elif base.startswith("parquet-"):
            table, s, skip = F.parquet_day(out, start_ms, end_ms)
        elif base.startswith("feather-"):
            import time
            t0 = time.perf_counter()
            table, _ = F.feather_read(out)
            table = F.day_filter(table, start_ms, end_ms)
            s = time.perf_counter() - t0
        elif base == "duckdb":
            table, s, skip = F.duckdb_day(out, start_ms, end_ms)
        elif base.startswith("clickhouse-"):
            s, skip = F.clickhouse_day(out, start_ms, end_ms)
            r["rows"] = F.clickhouse_table(
                out, f"WHERE date_time >= fromUnixTimestamp64Milli({start_ms}, 'UTC') AND "
                     f"date_time < fromUnixTimestamp64Milli({end_ms}, 'UTC')").num_rows
        elif base == "colpack":
            res = F.colpack_read(out, start_ms, end_ms, checksum=False)
            s, r["rows"], r["wall_s"] = res["read_s"], res["rows"], res["wall_s"]
            skip = {"units": "batches (65,536 rows)", "read": res["batches_read"], "total": res["batches_total"]}
            r["cat_s"] = F.colpack_cat(out, threads=threads, day=day)
        r["day_s"] = s
        r["skip"] = skip
        if table is not None:
            r["rows"] = table.num_rows
    elif op == "tocsv":
        (out,) = args
        if base.startswith("csv-"):
            r["tocsv_s"] = F.csv_decompress(base, out)
        elif base == "colpack":
            r["tocsv_s"] = F.colpack_cat(out, threads=threads)
    print(json.dumps(r))


if __name__ == "__main__":
    main()
