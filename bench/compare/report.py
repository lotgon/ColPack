"""Markdown tables from the results: python3 report.py <results dir>  (prints to stdout)."""

import glob
import json
import os
import sys

NAMES = {
    "csv-gzip9": "CSV + gzip -9",
    "csv-xz9": "CSV + xz -9",
    "csv-zstd19": "CSV + zstd -19",
    "csv-zstd22": "CSV + zstd --ultra -22 --long=31",
    "parquet-default": "Parquet, pyarrow defaults + zstd",
    "parquet-tuned": "Parquet, tuned",
    "feather-default": "Arrow IPC (Feather v2), zstd default",
    "feather-tuned": "Arrow IPC (Feather v2), tuned",
    "duckdb": "DuckDB database file",
    "duckdb-one-file": "DuckDB, one file for all months",
    "clickhouse-default": "ClickHouse MergeTree, default codec",
    "clickhouse-tuned": "ClickHouse MergeTree, tuned codecs",
    "colpack": "ColPack",
    "colpack-mt": "ColPack, 24 threads",
}
ORDER = list(NAMES)


def mb(b):
    return f"{b / 1e6:,.0f}" if b >= 1e7 else f"{b / 1e6:,.1f}"


def sizes_table(rdir):
    months = [json.load(open(p)) for p in sorted(glob.glob(os.path.join(rdir, "sizes", "*.json")))]
    rows = sum(m["rows"] for m in months)
    csv = sum(m["csv_bytes"] for m in months)
    print(f"{len(months)} months, {rows:,} ticks, CSV {csv / 1e9:.2f} GB ({csv / rows:.1f} B/tick); "
          f"empty cells: {sum(sum(m['nulls']) for m in months)}; "
          f"months with time not sorted: {sum(1 for m in months if not m['time_sorted'])}; "
          f"rows with the previous row's time: {sum(m['time_duplicates'] for m in months):,}\n")
    extra = {}
    p = os.path.join(rdir, "duckdb_one_file.json")
    if os.path.exists(p):
        extra["duckdb-one-file"] = json.load(open(p))
    cp_total = sum(m["formats"]["colpack"]["bytes"] for m in months if "colpack" in m["formats"])
    print("| Format | Months | Size, MB | B/tick | × ColPack | B/tick per month, min – max | Values equal | "
          "CSV byte for byte |")
    print("|---|---:|---:|---:|---:|---|---|---|")
    for fmt in ORDER:
        if fmt in extra:
            e = extra[fmt]
            print(f"| {NAMES[fmt]} | {e['months']} | {mb(e['bytes'])} | {e['bytes'] / e['rows']:.2f} | "
                  f"{e['bytes'] / cp_total:.2f} | | {e.get('values_equal', '')} | |")
            continue
        have = [m for m in months if fmt in m["formats"]]
        if not have:
            continue
        b = sum(m["formats"][fmt]["bytes"] for m in have)
        r = sum(m["rows"] for m in have)
        per = [m["formats"][fmt]["bytes"] / m["rows"] for m in have]
        eq = sum(1 for m in have if m["formats"][fmt].get("values_equal"))
        exact = [m["formats"][fmt].get("byte_exact") for m in have]
        exact_s = f"{sum(1 for x in exact if x)}/{len(have)}" if any(x is not None for x in exact) else "no (values only)"
        ratio = b / sum(m["formats"]["colpack"]["bytes"] for m in have if "colpack" in m["formats"]) \
            if all("colpack" in m["formats"] for m in have) else float("nan")
        lo = min(range(len(have)), key=lambda i: per[i])
        hi = max(range(len(have)), key=lambda i: per[i])
        print(f"| {NAMES[fmt]} | {len(have)} | {mb(b)} | {b / r:.2f} | {ratio:.2f} | "
              f"{per[lo]:.2f} ({have[lo]['month']}) – {per[hi]:.2f} ({have[hi]['month']}) | {eq}/{len(have)} | "
              f"{exact_s} |")
    print()
    # Head to head per month: ColPack against the smallest other format of that month.
    wins = {}
    for m in months:
        others = {f: v["bytes"] for f, v in m["formats"].items() if f != "colpack"}
        if "colpack" not in m["formats"] or not others:
            continue
        best = min(others, key=others.get)
        wins.setdefault(best, []).append(m["formats"]["colpack"]["bytes"] / others[best])
    for f, rs in wins.items():
        print(f"- Smallest competitor in {len(rs)} months: {NAMES[f]}; ColPack / it: "
              f"{min(rs):.2f} – {max(rs):.2f}")
    print()


def speed_tables(rdir):
    p = os.path.join(rdir, "speed.json")
    if not os.path.exists(p):
        return
    res = json.load(open(p))
    months = list(res)
    head = " | ".join(f"{m} ({res[m]['rows'] / 1e6:.2f} M)" for m in months)

    def table(title, cell, skip=()):
        print(f"**{title}**\n")
        print(f"| Format | {head} |")
        print("|---|" + "---:|" * len(months))
        for fmt in ORDER:
            if fmt in skip:
                continue
            cells = []
            for m in months:
                r = res[m]["formats"].get(fmt)
                cells.append(cell(r, res[m]) if r else "")
            if any(cells):
                print(f"| {NAMES[fmt]} | " + " | ".join(cells) + " |")
        print()

    table("Write: CSV file → format, M ticks/s (median of 3)",
          lambda r, m: f"{m['rows'] / r['write.write_s'] / 1e6:.2f}")
    table("Read the whole month into memory as columns, s (median of 3)",
          lambda r, m: f"{r['read.read_s']:.3f}" if "read.read_s" in r else "", skip=("colpack-mt",))
    table("To CSV text (decompressor / `colpack cat`) into /dev/null, s",
          lambda r, m: f"{r['tocsv.tocsv_s']:.3f}" if "tocsv.tocsv_s" in r else "")

    def day(r, m):
        sk = r.get("day.skip") or {}
        part = f" ({sk['read']}/{sk['total']})" if sk.get("total", 1) > 1 else ""
        return f"{r['day.day_s']:.3f}{part}"

    table("Read one day of the month, s (median of 3); in brackets the units read / in the file", day,
          skip=("colpack-mt",))
    print("Day rows: " + "; ".join(
        f"{m} {res[m]['day']}: " + ", ".join(sorted({str(r.get('day.rows')) for r in res[m]['formats'].values()}))
        for m in months))
    print()
    print("`colpack cat --from D --to D` (the day as CSV text, whole process): " + "; ".join(
        f"{m}: {res[m]['formats']['colpack']['day.cat_s']:.3f} s" for m in months if "colpack" in res[m]["formats"]))
    print()


if __name__ == "__main__":
    rdir = sys.argv[1]
    sizes_table(rdir)
    speed_tables(rdir)
