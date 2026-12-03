# ColPack file format

A `.colpack` file is a table: named, typed columns and rows, stored in batches of rows, each column of a batch
compressed on its own. All integers are little-endian. A varint is LEB128 (7 bits per byte, low first). Checksums
are CRC-32C (Castagnoli).

```
header    magic, version, schema, metadata, CRC-32C
batch*    self-contained batches (format 1 or 2), each with its own header and CRC-32C
trailer   the index (one fixed entry per batch) and the trailer metadata
footer    32 bytes: where the trailer is, its CRC-32C, the row count, the closing magic
```

The file is written front to back (a pipe will do) and read from the footer: a reader finds a batch by its key range
without reading the others. A file without its footer was not completed and is refused.

## Header

| Offset | Size | Field |
|---|---|---|
| 0 | 8 | magic `COLPACK\x1A` |
| 8 | 2 | container version: `1` |
| 10 | 2 | flags: zero |
| 12 | 4 | body length (i32), at most 64 MiB |
| 16 | body length | body |
| 16 + body | 4 | CRC-32C of bytes 0 .. 16 + body length |

Body:

```
varint column count (1..65535)
per column:
  string name
  byte   type: 1 time, 2 int64, 3 double, 4 string
  string unit (time columns: s, ms, us, 100ns, ns; otherwise empty)
  string text format (how the column is written as text, see "CSV"; may be empty)
map metadata
```

A string is a varint byte length and that many bytes of strict UTF-8. A map is a varint count and that many
(key, value) string pairs, keys in ordinal order, no key twice.

A time value is a signed 64-bit count of its column's unit since 1970-01-01 00:00:00 UTC.

## Batches

The batches follow the header back to back. Every batch is a self-contained batch of the formats below, its column
count and types equal to the schema's. A file of format 2 batches is what the writer produces; format 1 batches
(byte for byte those of HSM's table sensors) are also read.

## Trailer

```
varint batch count
per batch, 36 bytes:
  offset 0   i64  offset of the batch in the file
  offset 8   i32  stored length of the batch (its header included)
  offset 12  i32  row count
  offset 16  byte 1 when the batch has a key range, else 0
  offset 17  3    zero
  offset 20  i64  first key (the minimum of the first column), 0 without a key range
  offset 28  i64  last key (the maximum of the first column), 0 without a key range
map trailer metadata
```

The entries are in file order, without gaps or overlaps: the first batch starts right after the header, each one
right after the previous, the trailer right after the last. Every entry must agree with its batch's header.

## Footer (32 bytes, the end of the file)

| Offset | Size | Field |
|---|---|---|
| 0 | 8 | trailer offset (i64) |
| 8 | 4 | trailer length (i32), at most 64 MiB |
| 12 | 4 | CRC-32C of the trailer |
| 16 | 8 | row count (i64): the sum of the index's row counts |
| 24 | 8 | magic `\x1AKCAPLOC` |

## Batch header (48 bytes, both formats)

| Offset | Size | Field | Format 1 | Format 2 |
|---|---|---|---|---|
| 0 | 2 | magic | `HT` | `HT` |
| 2 | 1 | format version | 1 | 2 |
| 3 | 1 | encoder revision | ignored by readers | ignored by readers |
| 4 | 1 | flags | bit 0: the payload is one zstd frame | bit 1: the header has a key range |
| 5 | 3 | reserved | zero | zero |
| 8 | 4 | schema id (u32) | opaque | opaque (the CSV packer writes 0) |
| 12 | 4 | row count (i32) | 1..4,096 | 1..1,048,576 |
| 16 | 1 / 2 | column count | byte, 1..255 | u16, 1..65,535; rows × columns ≤ 16,777,216 |
| 17 / 18 | 3 / 2 | reserved | zero | zero |
| 20 | 4 | payload length (i32) | decompressed | equal to the stored length |
| 24 | 4 | stored length (i32) | the batch is `48 + stored length` bytes | same |
| 28 | 8 | first key | minimum of the time column | minimum of the first column with a key range, else 0 |
| 36 | 8 | last key | maximum of the time column | maximum, else 0 |
| 44 | 4 | CRC-32C | over bytes 0..43, then the stored bytes | same |

A format 2 batch has a key range exactly when its first column is a time or int64 column without a null row; the
decoder checks the flag and both keys against the decoded column.

## Batch format 1

HSM's table batch, unchanged: the first column is a time column without nulls, then time, int64 and double columns;
the whole payload is one zstd frame. Specified in [hsm-origin/table-batches-feature.md](hsm-origin/table-batches-feature.md)
("Byte layout (format version 1)").

## Batch format 2

Each column in a section of its own, compressed alone, so a column costs what its own statistics allow and a reader
decodes only the columns it asks for.

```
types       column count bytes: 1 time, 2 int64, 3 double, 4 string
directory   column count varints: the stored length of each section (at least 1)
sections    in column order; the payload ends with the last one
```

A section is a mode byte, then:

- `0`: the content as it is;
- `1`: one zstd frame (not skippable) that declares its content size, at most `rows × 16 + 1,024` bytes
  (plus 64 MiB for a string column); the declared size is checked before anything is decompressed.

The content is the column's presence, then, when at least one row is present (n present values), a stream of the n
present values; the content ends with the stream.

- **Presence** (as HSM's sealed chunks): `0` every row present, `1` no row present, `2` then `ceil(rows / 8)`
  bytes, bit i (byte i / 8, bit i % 8) set when row i is present; padding bits zero.
- **Time and int64 streams**, an encoding byte:
  - `0` raw: n × 8 bytes;
  - `1` integer coder: an `IntColumn` stream of the n values;
  - `4` scaled: a varint g ≥ 2, then an `IntColumn` stream of the n values divided by g (every value is a multiple
    of g; none is −2⁶³).
- **Double streams**: the exception list and the stream of format 1 (encoding `0` raw or `2` double coder).
- **String streams**: the encoding byte `3`, then a `StringColumn` stream of the n strings.

`IntColumn`, `DoubleColumn` and `StringColumn` are the layouts of HSM's sealed chunks, specified in
[hsm-origin/sealed-history-feature.md](hsm-origin/sealed-history-feature.md) ("Payload primitives", "Integer
column", "Double column", "String column"), with their bounds.

A null cell decodes as 0 (time, int64, double: bits 0) or a null string.

### The encoder's choice (encoder revision 1)

A reader depends on none of this. Per column, every candidate below is built; each candidate's content is
compressed with zstd level 15, and the smallest section (stored or compressed, whichever is smaller) is written.

- Time and int64: one constant; varints of residuals of order 0, 1 and 2; the same of the values divided by their
  greatest common divisor when it is at least 2; raw.
- Double: the rule of format 1 (decimal mantissas with at most `max(1, n / 256)` exceptions, else XOR or Gorilla);
  raw.
- String: the string coder's own choice (constant, dictionary or template).

Measured on EURCHF ticks of 2022-01 (3,153,668 rows, five columns: time in ms, bid and ask prices, two volumes),
one batch every N rows:

| Rows per batch | Bytes per row | Encode, ns per row, one thread | Decode, ns per row, one thread |
|---:|---:|---:|---:|
| 4,096 | 2.824 | 7,355 | 110 |
| 16,384 | 2.689 | 7,394 | 56 |
| **65,536** | **2.629** | 5,781 | 51 |
| 262,144 | 2.818 | 4,963 | 48 |
| 1,048,576 | 2.782 | 6,607 | 45 |

65,536 is the default. The same month in batch format 1 with 65,536-row batches and one zstd frame per batch was
3.09 bytes per row; its CSV compressed with zstd -19 was 4.81.

## CSV

`colpack pack` stores a CSV so that `colpack unpack` writes it back byte for byte; a pack that could not do so fails.
Each column's type and text format are inferred from all its cells (an empty cell is null):

| Text format | Type | Cells |
|---|---|---|
| `int` | int64 | canonical integers: an optional `-`, no leading zeros, no `+`, no `-0` |
| a time pattern, e.g. `yyyy-MM-dd HH:mm:ss.fff` | time | the pattern exactly; the unit is that of its fraction digits |
| `plain` | double | decimals that are the shortest text of their value without an exponent |
| `fixed:n` | double | decimals with exactly n fraction digits |
| `csv` | string | any text, quoted only where it has to be (a delimiter, a quote or a line break inside; `""` for an empty string, which an empty cell, null, is not) |
| `raw` | string | the cell's bytes as they were, quotes included |

While packing, every row is formatted back from its decoded values and compared with the bytes it came from.

Header metadata: `csv.delimiter`, `csv.newline` (`lf` or `crlf`), `csv.header` (the header line as it was, when
there was one), `csv.final_newline` (`1` or `0`), `csv.bom` (`1` or `0`). Trailer metadata: `csv.bytes`, the size
of the CSV.
