// What Explorer shows of a .colpack file: read from its header, footer and index only (never its batches),
// with every length and checksum checked. Specified in docs/format.md.
#pragma once

#include <cstdint>
#include <string>
#include <vector>
#include <utility>

namespace colpack {

struct ColumnInfo {
    std::wstring name;
    uint8_t type = 0; // 1 time, 2 int64, 3 double, 4 string
    std::wstring unit;
    std::wstring text_format;
};

struct FileInfo {
    std::vector<ColumnInfo> columns;
    std::vector<std::pair<std::wstring, std::wstring>> metadata;          // the header's
    std::vector<std::pair<std::wstring, std::wstring>> trailer_metadata;  // the trailer's
    int64_t rows = 0;
    int64_t batches = 0;
    bool has_key_range = false; // some batch has one
    int64_t first_key = 0;      // the minimum over the batches with a key range
    int64_t last_key = 0;       // the maximum
    int64_t csv_bytes = -1;     // the size of the CSV it was packed from; -1 when not packed from a CSV

    // The value of a header metadata key, or of a trailer one; empty when absent.
    std::wstring Meta(const wchar_t* key) const;
    std::wstring TrailerMeta(const wchar_t* key) const;
};

// Reads a .colpack file. Returns false (and an English reason) for anything that is not a complete, undamaged
// ColPack container. Never throws.
bool ReadFileInfo(const wchar_t* path, FileInfo& info, std::wstring& error) noexcept;

// The same over a whole file in memory (for tests).
bool ParseFileInfo(const uint8_t* data, size_t length, FileInfo& info, std::wstring& error) noexcept;

uint32_t Crc32C(const uint8_t* data, size_t length) noexcept;

// "2022-01-03 00:00:00.123" for a time column's value in its unit (s, ms, us, 100ns, ns), UTC; the number for others.
std::wstring KeyText(int64_t value, const ColumnInfo& key);

} // namespace colpack
