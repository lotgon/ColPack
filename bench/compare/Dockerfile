# syntax=docker/dockerfile:1
# The benchmark image: every format's tool in one Linux image, so that every format is timed on the same OS.
# Build from the ColPack repository root (Dockerfile.dockerignore next to this file keeps the context small):
#   docker build -f bench/compare/Dockerfile -t colpack-compare .

ARG CLICKHOUSE_VERSION=26.11.10.7
ARG PYTHON_IMAGE=python:3.13-slim-trixie

# ColPack's own CLI and the column reader, NativeAOT for linux-x64.
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
RUN apt-get update && apt-get install -y --no-install-recommends clang zlib1g-dev && rm -rf /var/lib/apt/lists/*
WORKDIR /src
COPY src/ColPack/ src/ColPack/
COPY src/ColPack.Cli/ src/ColPack.Cli/
COPY bench/compare/colpack-read/ bench/compare/colpack-read/
RUN dotnet publish src/ColPack.Cli -c Release -r linux-x64 -o /out/colpack \
 && dotnet publish bench/compare/colpack-read -c Release -r linux-x64 -o /out/colpack-read

FROM clickhouse/clickhouse-server:${CLICKHOUSE_VERSION} AS clickhouse

FROM ${PYTHON_IMAGE}
ARG PYARROW_VERSION=26.0.1
ARG DUCKDB_VERSION=2.0.1
RUN apt-get update && apt-get install -y --no-install-recommends zstd xz-utils gzip util-linux procps \
 && rm -rf /var/lib/apt/lists/*
RUN pip install --no-cache-dir numpy==2.5.5 "pyarrow${PYARROW_VERSION:+==$PYARROW_VERSION}" "duckdb${DUCKDB_VERSION:+==$DUCKDB_VERSION}"
COPY --from=clickhouse /usr/bin/clickhouse /usr/local/bin/clickhouse
COPY --from=build /out/colpack/colpack /usr/local/bin/colpack
COPY --from=build /out/colpack-read/colpack-read /usr/local/bin/colpack-read
WORKDIR /bench
