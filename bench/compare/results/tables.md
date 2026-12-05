76 months, 234,723,700 ticks, CSV 12.91 GB (55.0 B/tick); empty cells: 0; months with time not sorted: 0; rows with the previous row's time: 503,706

| Format | Months | Size, MB | B/tick | × ColPack | B/tick per month, min – max | Values equal | CSV byte for byte |
|---|---:|---:|---:|---:|---|---|---|
| CSV + gzip -9 | 76 | 1,399 | 5.96 | 2.79 | 5.26 (2024-10) – 7.06 (2021-01) | 76/76 | 76/76 |
| CSV + xz -9 | 76 | 909 | 3.87 | 1.82 | 3.29 (2024-10) – 4.78 (2021-01) | 76/76 | 76/76 |
| CSV + zstd -19 | 76 | 1,030 | 4.39 | 2.06 | 3.76 (2024-10) – 5.42 (2021-04) | 76/76 | 76/76 |
| CSV + zstd --ultra -22 --long=31 | 76 | 1,030 | 4.39 | 2.06 | 3.77 (2024-11) – 5.42 (2021-04) | 76/76 | 76/76 |
| Parquet, pyarrow defaults + zstd | 76 | 1,023 | 4.36 | 2.04 | 3.63 (2024-10) – 5.52 (2021-04) | 76/76 | no (values only) |
| Parquet, tuned | 76 | 629 | 2.68 | 1.26 | 2.15 (2024-10) – 3.51 (2021-04) | 76/76 | no (values only) |
| Arrow IPC (Feather v2), zstd default | 76 | 925 | 3.94 | 1.85 | 3.16 (2024-10) – 5.13 (2021-01) | 76/76 | no (values only) |
| Arrow IPC (Feather v2), tuned | 76 | 766 | 3.26 | 1.53 | 2.75 (2024-10) – 4.14 (2021-02) | 76/76 | no (values only) |
| DuckDB database file | 76 | 1,754 | 7.47 | 3.50 | 4.37 (2026-03) – 10.39 (2021-12) | 76/76 | no (values only) |
| DuckDB, one file for all months | 76 | 1,735 | 7.39 | 3.47 | | per month files: yes | |
| ClickHouse MergeTree, default codec | 76 | 1,383 | 5.89 | 2.76 | 3.25 (2024-10) – 11.83 (2021-01) | 76/76 | no (values only) |
| ClickHouse MergeTree, tuned codecs | 76 | 637 | 2.72 | 1.27 | 2.11 (2024-10) – 3.72 (2021-02) | 76/76 | no (values only) |
| ColPack | 76 | 501 | 2.13 | 1.00 | 1.69 (2024-10) – 2.99 (2021-02) | 76/76 | 76/76 |

- Smallest competitor in 41 months: Parquet, tuned; ColPack / it: 0.76 – 0.87
- Smallest competitor in 35 months: ClickHouse MergeTree, tuned codecs; ColPack / it: 0.75 – 0.85

**Write: CSV file → format, M ticks/s (median of 3)**

| Format | 2020-08 (1.85 M) | 2023-01 (4.84 M) | 2026-11 (2.15 M) |
|---|---:|---:|---:|
| CSV + gzip -9 | 0.21 | 0.23 | 0.26 |
| CSV + xz -9 | 0.05 | 0.06 | 0.06 |
| CSV + zstd -19 | 0.05 | 0.06 | 0.05 |
| CSV + zstd --ultra -22 --long=31 | 0.03 | 0.02 | 0.02 |
| Parquet, pyarrow defaults + zstd | 3.97 | 4.48 | 4.76 |
| Parquet, tuned | 0.16 | 0.18 | 0.26 |
| Arrow IPC (Feather v2), zstd default | 3.91 | 4.90 | 5.18 |
| Arrow IPC (Feather v2), tuned | 0.12 | 0.15 | 0.18 |
| DuckDB database file | 3.37 | 2.70 | 3.81 |
| ClickHouse MergeTree, default codec | 5.10 | 3.56 | 4.81 |
| ClickHouse MergeTree, tuned codecs | 0.08 | 0.11 | 0.10 |
| ColPack | 0.13 | 0.21 | 0.31 |
| ColPack, 24 threads | 0.65 | 1.00 | 0.88 |

**Read the whole month into memory as columns, s (median of 3)**

| Format | 2020-08 (1.85 M) | 2023-01 (4.84 M) | 2026-11 (2.15 M) |
|---|---:|---:|---:|
| CSV + gzip -9 | 0.377 | 0.915 | 0.384 |
| CSV + xz -9 | 0.675 | 1.489 | 0.678 |
| CSV + zstd -19 | 0.468 | 0.944 | 0.345 |
| CSV + zstd --ultra -22 --long=31 | 0.361 | 0.865 | 0.384 |
| Parquet, pyarrow defaults + zstd | 0.044 | 0.094 | 0.043 |
| Parquet, tuned | 0.053 | 0.099 | 0.051 |
| Arrow IPC (Feather v2), zstd default | 0.064 | 0.125 | 0.044 |
| Arrow IPC (Feather v2), tuned | 0.033 | 0.076 | 0.035 |
| DuckDB database file | 0.100 | 0.294 | 0.156 |
| ClickHouse MergeTree, default codec | 0.039 | 0.111 | 0.036 |
| ClickHouse MergeTree, tuned codecs | 0.033 | 0.062 | 0.028 |
| ColPack | 0.167 | 0.408 | 0.173 |

**To CSV text (decompressor / `colpack cat`) into /dev/null, s**

| Format | 2020-08 (1.85 M) | 2023-01 (4.84 M) | 2026-11 (2.15 M) |
|---|---:|---:|---:|
| CSV + gzip -9 | 0.213 | 0.642 | 0.232 |
| CSV + xz -9 | 0.328 | 0.737 | 0.325 |
| CSV + zstd -19 | 0.073 | 0.143 | 0.052 |
| CSV + zstd --ultra -22 --long=31 | 0.065 | 0.145 | 0.064 |
| ColPack | 0.430 | 0.958 | 0.548 |
| ColPack, 24 threads | 0.091 | 0.154 | 0.109 |

**Read one day of the month, s (median of 3); in brackets the units read / in the file**

| Format | 2020-08 (1.85 M) | 2023-01 (4.84 M) | 2026-11 (2.15 M) |
|---|---:|---:|---:|
| CSV + gzip -9 | 0.372 | 0.974 | 0.384 |
| CSV + xz -9 | 0.631 | 1.483 | 0.707 |
| CSV + zstd -19 | 0.359 | 0.918 | 0.341 |
| CSV + zstd --ultra -22 --long=31 | 0.381 | 0.919 | 0.386 |
| Parquet, pyarrow defaults + zstd | 0.030 (1/2) | 0.031 (1/5) | 0.025 (1/3) |
| Parquet, tuned | 0.052 | 0.104 | 0.056 |
| Arrow IPC (Feather v2), zstd default | 0.064 | 0.140 | 0.049 |
| Arrow IPC (Feather v2), tuned | 0.038 | 0.086 | 0.043 |
| DuckDB database file | 0.055 (2/16) | 0.058 (3/40) | 0.069 (1/18) |
| ClickHouse MergeTree, default codec | 0.014 (17/226) | 0.023 (37/591) | 0.013 (13/263) |
| ClickHouse MergeTree, tuned codecs | 0.012 (17/226) | 0.015 (37/591) | 0.011 (13/263) |
| ColPack | 0.017 (3/29) | 0.050 (6/74) | 0.026 (3/33) |

Day rows: 2020-08 2020-08-12: 127768; 2023-01 2023-01-18: 292100; 2026-11 2026-11-18: 97535

`colpack cat --from D --to D` (the day as CSV text, whole process): 2020-08: 0.046 s; 2023-01: 0.098 s; 2026-11: 0.050 s

