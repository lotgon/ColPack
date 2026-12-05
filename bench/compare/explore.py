"""Tuning search for the "best effort" settings of Parquet, Arrow IPC and ClickHouse, column by column.

    python3 explore.py [--only=parquet|feather|clickhouse] <csv dir> <work dir> <out.json> <month>...

Each candidate is one column written alone (Parquet, Arrow IPC) or one column of a single ClickHouse part holding
every candidate side by side; the size is that column's compressed bytes. The smallest candidate per column, summed
over the months, is what formats.py takes as the tuned setting.
"""

import json
import os
import shutil
import sys
from concurrent.futures import ProcessPoolExecutor

import pyarrow as pa
import pyarrow.feather as feather
import pyarrow.parquet as pq

import formats as F

LEVELS = [3, 9, 19, 22]


# Page layouts: pyarrow's default (1 MiB pages, at most 20,000 rows each), and pages bounded by bytes only.
PAGES = {"pages default": {},
         "pages 1M": dict(data_page_size=1 << 20, max_rows_per_page=1 << 24),
         "pages 64M": dict(data_page_size=64 << 20, max_rows_per_page=1 << 24)}
PARQUET_LEVELS = [3, 19, 22]


def parquet_candidates(name, typ):
    """(label, write_table kwargs) for one column."""
    out = []
    encodings = ["PLAIN"]
    if pa.types.is_floating(typ):
        encodings.append("BYTE_STREAM_SPLIT")
    else:
        encodings += ["DELTA_BINARY_PACKED", "BYTE_STREAM_SPLIT"]
    for level in PARQUET_LEVELS:
        for page_label, page in PAGES.items():
            out.append((f"dict zstd{level} {page_label}",
                        dict(use_dictionary=True, compression="zstd", compression_level=level, **page)))
            for enc in encodings:
                out.append((f"{enc} zstd{level} {page_label}",
                            dict(use_dictionary=False, column_encoding={name: enc}, compression="zstd",
                                 compression_level=level, **page)))
    return out


def explore_parquet(table, work):
    res = {}
    for name in F.COLUMNS:
        col = table.select([name])
        variants = {name: col}
        if name.endswith("volume"):
            # Volumes are whole numbers in this data: the same values as int64, for information.
            variants[name + " as int64"] = pa.table({name: col.column(0).cast(pa.int64())})
        for label_col, t in variants.items():
            sizes = {}
            for label, kw in parquet_candidates(name, t.schema.field(0).type):
                path = os.path.join(work, "c.parquet")
                pq.write_table(t, path, row_group_size=16 * 1024 * 1024, **kw)
                md = pq.ParquetFile(path).metadata
                sizes[label] = sum(md.row_group(i).column(0).total_compressed_size for i in range(md.num_row_groups))
            res[label_col] = sizes
    return res


def explore_feather(table, work):
    res = {}
    path = os.path.join(work, "c.arrow")
    for level in LEVELS:
        for chunk in (None, 1 << 20, 16 << 20):
            feather.write_feather(table, path, compression="zstd", compression_level=level, chunksize=chunk)
            res[f"zstd{level} chunk{'default' if chunk is None else chunk}"] = os.path.getsize(path)
    return res


CH_CANDIDATES = {
    "date_time": ("DateTime64(3, 'UTC')",
                  ["", "LZ4", "ZSTD(3)", "ZSTD(22)", "Delta, ZSTD(22)", "DoubleDelta", "DoubleDelta, ZSTD(22)",
                   "T64, ZSTD(22)", "Delta, T64, ZSTD(3)", "Delta, T64, ZSTD(9)", "Delta, T64, ZSTD(22)",
                   "DoubleDelta, T64, ZSTD(22)", "Delta, GCD, T64, ZSTD(22)"]),
    "price": ("Float64",
              ["", "LZ4", "ZSTD(3)", "ZSTD(22)", "Gorilla", "Gorilla, ZSTD(22)", "FPC", "FPC, ZSTD(22)",
               "Delta, ZSTD(3)", "Delta, ZSTD(9)", "Delta, ZSTD(22)", "DoubleDelta, ZSTD(22)"]),
    "volume": ("Float64",
               ["", "LZ4", "ZSTD(3)", "ZSTD(22)", "Gorilla, ZSTD(22)", "FPC, ZSTD(22)", "Delta, ZSTD(22)"]),
    "volume as Int64": ("Int64", ["ZSTD(22)", "T64, ZSTD(22)", "Delta, ZSTD(22)", "GCD, ZSTD(22)",
                                  "GCD, T64, ZSTD(22)"]),
}


def explore_clickhouse(csv_path, work):
    d = os.path.join(work, "ch")
    if os.path.exists(d):
        shutil.rmtree(d)
    os.makedirs(d)
    cols, select, labels = [], [], {}
    i = 0
    for name in F.COLUMNS:
        kinds = ["date_time"] if name == "date_time" else (
            ["price"] if name.endswith("price") else ["volume", "volume as Int64"])
        for kind in kinds:
            typ, codecs = CH_CANDIDATES[kind]
            for codec in codecs:
                c = f"c{i}"
                i += 1
                cols.append(f"{c} {typ}" + (f" CODEC({codec})" if codec else ""))
                select.append(f"CAST({name} AS {typ})" if c != "c0" else name)
                labels[c] = (name + (" as Int64" if kind == "volume as Int64" else ""), codec or "default")
    plain = F.ch_structure()
    sql = (f"CREATE TABLE e ({', '.join(cols)}) ENGINE = MergeTree ORDER BY c0; "
           f"INSERT INTO e SELECT {', '.join(select)} FROM file('{csv_path}', CSVWithNames, '{plain}') "
           f"SETTINGS format_csv_delimiter=';', precise_float_parsing=1, {F.CH_SINGLE}, {F.CH_ONE_PART}")
    F.ch_query(d, sql)
    out, _ = F.ch_query(d, "SELECT name, data_compressed_bytes + marks_bytes FROM system.columns "
                           "WHERE table = 'e' FORMAT TSV")
    parts, _ = F.ch_query(d, "SELECT count() FROM system.parts WHERE table = 'e' AND active FORMAT TSV")
    res = {"parts": int(parts.decode().strip())}
    for line in out.decode().splitlines():
        c, size = line.split("\t")
        col, codec = labels[c]
        res.setdefault(col, {})[codec] = int(size)
    shutil.rmtree(d)
    return res


def one_month(args):
    csv_dir, work_root, month, only = args
    F.single_thread()
    work = os.path.join(work_root, "explore-" + month)
    os.makedirs(work, exist_ok=True)
    csv_path = os.path.join(csv_dir, month + ".csv")
    table = F.parse_csv(csv_path)
    res = {"rows": table.num_rows}
    if only in ("", "parquet"):
        res["parquet"] = explore_parquet(table, work)
    if only in ("", "feather"):
        res["feather"] = explore_feather(table, work)
    if only in ("", "clickhouse"):
        res["clickhouse"] = explore_clickhouse(csv_path, work)
    shutil.rmtree(work)
    return month, res


def main():
    args = sys.argv[1:]
    only = ""
    if args[0].startswith("--only="):  # redo one section, keep the others of out.json
        only = args.pop(0).split("=", 1)[1]
    csv_dir, work_root, out_path, months = args[0], args[1], args[2], args[3:]
    with ProcessPoolExecutor(len(months)) as ex:
        new = dict(ex.map(one_month, [(csv_dir, work_root, m, only) for m in months]))
    results = json.load(open(out_path)) if only and os.path.exists(out_path) else {}
    for m, r in new.items():
        results.setdefault(m, {}).update(r)
    with open(out_path, "w") as f:
        json.dump(results, f, indent=1)

    # The smallest candidate per column, summed over the months.
    def best(section):
        cols = results[months[0]][section]
        for col, cands in cols.items():
            if not isinstance(cands, dict):
                continue
            totals = {k: sum(results[m][section][col][k] for m in months) for k in cands}
            ranked = sorted(totals.items(), key=lambda kv: kv[1])
            print(f"{section:10} {col:22} best {ranked[0][0]:32} {ranked[0][1]:>11,}   "
                  f"then {ranked[1][0]} {ranked[1][1]:,}; worst {ranked[-1][0]} {ranked[-1][1]:,}")

    best("parquet")
    best("clickhouse")
    tot = {k: sum(results[m]["feather"][k] for m in months) for k in results[months[0]]["feather"]}
    for k, v in sorted(tot.items(), key=lambda kv: kv[1])[:4]:
        print(f"feather    {k:32} {v:,}")


if __name__ == "__main__":
    main()
