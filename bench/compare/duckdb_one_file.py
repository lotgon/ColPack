"""One DuckDB database file holding all months (what a user of DuckDB would keep), built from the per-month files
that sizes.py --keep-duckdb left: python3 duckdb_one_file.py <month files dir> <out.duckdb> <out.json>"""

import glob
import json
import os
import sys

import duckdb

src_dir, out, out_json = sys.argv[1:4]
for p in (out, out + ".wal"):
    if os.path.exists(p):
        os.remove(p)
con = duckdb.connect(out, config={"threads": 1})
files = sorted(glob.glob(os.path.join(src_dir, "*.duckdb")))
con.execute("CREATE TABLE t (date_time TIMESTAMP_MS, bid_price DOUBLE, bid_volume DOUBLE, ask_price DOUBLE, "
            "ask_volume DOUBLE)")
for i, f in enumerate(files):
    con.execute(f"ATTACH '{f}' AS m (READ_ONLY)")
    con.execute("INSERT INTO t SELECT * FROM m.t")
    con.execute("DETACH m")
con.execute("CHECKPOINT")
rows = con.execute("SELECT count(*) FROM t").fetchone()[0]
con.close()
res = {"months": len(files), "rows": rows, "bytes": os.path.getsize(out), "values_equal": "per month files: yes"}
json.dump(res, open(out_json, "w"), indent=1)
print(res)
os.remove(out)
