#!/usr/bin/env bash
# Runs a command in the benchmark image with the data (read-only), the work volume and this folder mounted.
#   DATA=<folder of "EURCHF ticks YYYY-MM.csv.zst"> ./run-docker.sh <command>...
set -euo pipefail
here="$(cd "$(dirname "$0")" && (pwd -W 2>/dev/null || pwd))"
DATA="${DATA:-C:/project/gitea_local/FinancialFigures/ForexTest/Quotes/Ticks/EURCHF}"
WORK_VOLUME="${WORK_VOLUME:-colpack-bench-work}"
MSYS_NO_PATHCONV=1 exec docker run --rm --init \
  -v "$DATA:/data:ro" -v "$WORK_VOLUME:/work" -v "$here:/bench" \
  -w /bench colpack-compare "$@"
