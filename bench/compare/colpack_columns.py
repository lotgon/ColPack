"""Bytes per column of .colpack files (format 2 batches), from the batch directories (docs/format.md):
    python3 colpack_columns.py <file.colpack>...
Prints per file the rows, and per column its section bytes and bytes per row; batch headers and the
container (header, index, footer) are listed apart."""

import struct
import sys


def varint(b, i):
    v = s = 0
    while True:
        x = b[i]
        i += 1
        v |= (x & 0x7F) << s
        s += 7
        if x < 0x80:
            return v, i


def columns(path):
    data = open(path, "rb").read()
    t_off, t_len, _, rows = struct.unpack_from("<qiIq", data, len(data) - 32)
    trailer = data[t_off:t_off + t_len]
    n, i = varint(trailer, 0)
    per_col, headers = None, 0
    for k in range(n):
        off, length = struct.unpack_from("<qi", trailer, i + 36 * k)
        batch = data[off:off + length]
        assert batch[:2] == b"HT" and batch[2] == 2, "format 2 batches only"
        ncol = struct.unpack_from("<H", batch, 16)[0]
        p = 48 + ncol  # past the header and the types
        lens = []
        for _ in range(ncol):
            v, p = varint(batch, p)
            lens.append(v)
        per_col = per_col or [0] * ncol
        for c, v in enumerate(lens):
            per_col[c] += v
        headers += p  # header, types and directory
    return rows, per_col, headers, len(data) - sum(per_col) - headers


if __name__ == "__main__":
    for path in sys.argv[1:]:
        rows, cols, headers, container = columns(path)
        print(path, f"rows {rows}")
        for c, v in enumerate(cols):
            print(f"  column {c}: {v:>11,} bytes  {v / rows:.3f} B/row")
        print(f"  batch headers + directories: {headers:,}; container: {container:,}")
