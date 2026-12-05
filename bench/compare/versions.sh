#!/bin/sh
# Versions of every tool in the benchmark image, and the machine as the container sees it.
python3 -c "import sys, numpy, pyarrow, duckdb; print('python', sys.version.split()[0]); print('pyarrow', pyarrow.__version__); print('duckdb', duckdb.__version__); print('numpy', numpy.__version__)"
zstd --version
xz --version | head -1
gzip --version | head -1
clickhouse local --version
echo "colpack (ColPack.Cli 0.1.0, built from this repository)"
echo "debian $(cat /etc/debian_version)"
echo "kernel $(uname -r)"
lscpu | grep -E "Model name|^CPU\(s\)"
free -g | head -2
