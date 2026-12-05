"""Write and read speeds on three months, the median of RUNS runs, every run a fresh process pinned to one CPU.

    python3 speed.py <data dir> <work dir> <results.json> [--runs 3] [--cpu 3] [--formats a,b] [--months m,..]

Inputs and outputs live in the work dir (a Docker volume: ext4 in the Docker VM) and are in the page cache when
timed (each file is read once before the runs). Formats run one after another, never two at once.
"""

import argparse
import json
import os
import shutil
import statistics
import subprocess
from datetime import datetime, timedelta, timezone

MONTHS = {"2020-08": "2020-08-12", "2023-01": "2023-01-18", "2026-11": "2026-11-18"}  # month: the day read
FORMATS = ["csv-gzip9", "csv-xz9", "csv-zstd19", "csv-zstd22", "parquet-default", "parquet-tuned",
           "feather-default", "feather-tuned", "duckdb", "clickhouse-default", "clickhouse-tuned", "colpack",
           "colpack-mt"]
EXT = {"csv-gzip9": ".csv.gz", "csv-xz9": ".csv.xz", "csv-zstd19": ".csv.zst", "csv-zstd22": ".csv.22.zst",
       "parquet-default": ".parquet", "parquet-tuned": ".tuned.parquet", "feather-default": ".arrow",
       "feather-tuned": ".tuned.arrow", "duckdb": ".duckdb", "clickhouse-default": ".ch",
       "clickhouse-tuned": ".tuned.ch", "colpack": ".colpack", "colpack-mt": ".mt.colpack"}


def op(cpu, *args):
    cmd = (["taskset", "-c", str(cpu)] if cpu is not None else []) + ["python3", "/bench/op.py", *map(str, args)]
    r = subprocess.run(cmd, capture_output=True, check=False)
    if r.returncode != 0:
        raise RuntimeError(f"{args}: {r.stderr.decode(errors='replace')[-1500:]}")
    return json.loads(r.stdout.decode().strip().splitlines()[-1])


def size_of(path):
    if os.path.isdir(path):
        return sum(os.path.getsize(os.path.join(d, f)) for d, _, fs in os.walk(path) for f in fs)
    return os.path.getsize(path)


def warm(path):
    paths = [os.path.join(d, f) for d, _, fs in os.walk(path) for f in fs] if os.path.isdir(path) else [path]
    for p in paths:
        with open(p, "rb") as f:
            while f.read(1 << 24):
                pass


def median_of(runs, key):
    vals = [r[key] for r in runs if r.get(key) is not None]
    return statistics.median(vals) if vals else None


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("data_dir")
    ap.add_argument("work_dir")
    ap.add_argument("results")
    ap.add_argument("--runs", type=int, default=3)
    ap.add_argument("--cpu", type=int, default=3)
    ap.add_argument("--formats", default=",".join(FORMATS))
    ap.add_argument("--months", default=",".join(MONTHS))
    ap.add_argument("--force", action="store_true")
    a = ap.parse_args()

    results = json.load(open(a.results)) if os.path.exists(a.results) else {}
    for month in a.months.split(","):
        day = MONTHS[month]
        d0 = datetime.strptime(day, "%Y-%m-%d").replace(tzinfo=timezone.utc)
        start_ms = int(d0.timestamp() * 1000)
        end_ms = int((d0 + timedelta(days=1)).timestamp() * 1000)
        work = os.path.join(a.work_dir, "speed", month)
        os.makedirs(work, exist_ok=True)
        csv_path = os.path.join(work, month + ".csv")
        if not os.path.exists(csv_path):
            with open(csv_path + ".tmp", "wb") as f:
                subprocess.run(["zstd", "-q", "-dc", os.path.join(a.data_dir, f"EURCHF ticks {month}.csv.zst")],
                               stdout=f, check=True)
            os.replace(csv_path + ".tmp", csv_path)
        mres = results.setdefault(month, {"day": day, "formats": {}})
        rows = sum(1 for _ in open(csv_path, "rb")) - 1
        mres["rows"] = rows
        mres["csv_bytes"] = os.path.getsize(csv_path)
        for fmt in a.formats.split(","):
            if fmt in mres["formats"] and not a.force:
                continue
            cpu = None if fmt == "colpack-mt" else a.cpu
            out = os.path.join(work, month + EXT[fmt])
            warm(csv_path)
            writes = []
            for _ in range(a.runs):
                if os.path.isdir(out):
                    shutil.rmtree(out)
                elif os.path.exists(out):
                    os.remove(out)
                writes.append(op(cpu, "write", fmt, csv_path, out))
            warm(out)
            reads = [op(cpu, "read", fmt, out) for _ in range(a.runs)]
            days = [op(cpu, "day", fmt, out, start_ms, end_ms, day) for _ in range(a.runs)]
            tocsv = [op(cpu, "tocsv", fmt, out) for _ in range(a.runs)] \
                if fmt.startswith("csv-") or fmt.startswith("colpack") else []
            r = {"bytes": size_of(out), "threads": "all (24)" if cpu is None else "1 CPU (taskset)"}
            for name, runs, keys in (("write", writes, ["write_s", "parse_s", "encode_s"]),
                                     ("read", reads, ["read_s", "wall_s"]),
                                     ("day", days, ["day_s", "wall_s", "cat_s"]),
                                     ("tocsv", tocsv, ["tocsv_s"])):
                for k in keys:
                    m = median_of(runs, k)
                    if m is not None:
                        r[f"{name}.{k}"] = m
                r[f"{name}.runs"] = runs
            r["read.rows"] = reads[0].get("rows")
            r["day.rows"] = days[0].get("rows")
            r["day.skip"] = days[0].get("skip")
            mres["formats"][fmt] = r
            print(f"{month} {fmt:20} write {r['write.write_s']:.3f} s  read {r.get('read.read_s', 0):.3f} s  "
                  f"day {r.get('day.day_s', 0):.3f} s  rows {r['read.rows']} day rows {r['day.rows']}", flush=True)
            with open(a.results + ".tmp", "w") as f:
                json.dump(results, f, indent=1)
            os.replace(a.results + ".tmp", a.results)


if __name__ == "__main__":
    main()
