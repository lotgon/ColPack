#include "colpack_info.h"

#include <windows.h>

#include <cstring>
#include <functional>
#include <new>

namespace colpack {
namespace {

constexpr uint8_t kHeaderMagic[8] = {'C', 'O', 'L', 'P', 'A', 'C', 'K', 0x1A};
constexpr uint8_t kFooterMagic[8] = {0x1A, 'K', 'C', 'A', 'P', 'L', 'O', 'C'};
constexpr uint16_t kContainerVersion = 1;
constexpr int kHeaderPrefixSize = 16;
constexpr int kFooterSize = 32;
constexpr int kIndexEntrySize = 36;
constexpr int kBatchHeaderSize = 48;
constexpr int64_t kMaxSectionLength = 64LL << 20;
constexpr uint64_t kMaxColumns = 65535;
constexpr int64_t kMaxRowsPerBatch = 1 << 20;
constexpr size_t kMaxStringBytes = 1 << 20;     // what Explorer accepts of one name or metadata text
constexpr size_t kMaxMetadataEntries = 4096;    // and of one metadata map

uint32_t g_table[8][256];
INIT_ONCE g_table_once = INIT_ONCE_STATIC_INIT;

BOOL CALLBACK BuildTable(PINIT_ONCE, PVOID, PVOID*) {
    for (uint32_t i = 0; i < 256; i++) {
        uint32_t c = i;
        for (int k = 0; k < 8; k++)
            c = (c & 1) ? (c >> 1) ^ 0x82F63B78u : c >> 1;
        g_table[0][i] = c;
    }
    for (uint32_t i = 0; i < 256; i++)
        for (int t = 1; t < 8; t++)
            g_table[t][i] = (g_table[t - 1][i] >> 8) ^ g_table[0][g_table[t - 1][i] & 0xFF];
    return TRUE;
}

uint16_t U16(const uint8_t* p) { return static_cast<uint16_t>(p[0] | (p[1] << 8)); }
uint32_t U32(const uint8_t* p) { return p[0] | (p[1] << 8) | (p[2] << 16) | (static_cast<uint32_t>(p[3]) << 24); }
int32_t I32(const uint8_t* p) { return static_cast<int32_t>(U32(p)); }
int64_t I64(const uint8_t* p) { return static_cast<int64_t>(U32(p) | (static_cast<uint64_t>(U32(p + 4)) << 32)); }

// Bounds-checked reads over a byte range; every failure leaves ok() false and later reads return zeros.
class Cursor {
public:
    Cursor(const uint8_t* data, size_t length) : p_(data), end_(data + length) {}

    bool ok() const { return ok_; }
    size_t remaining() const { return static_cast<size_t>(end_ - p_); }

    uint8_t Byte() {
        if (!ok_ || p_ >= end_) return Fail(), 0;
        return *p_++;
    }

    uint64_t VarUInt() {
        uint64_t value = 0;
        for (int shift = 0; shift < 64; shift += 7) {
            uint8_t b = Byte();
            if (!ok_) return 0;
            if (shift == 63 && b > 1) return Fail(), 0;
            value |= static_cast<uint64_t>(b & 0x7F) << shift;
            if (!(b & 0x80)) return value;
        }
        return Fail(), 0;
    }

    // A count no larger than `max`.
    size_t Count(uint64_t max) {
        uint64_t n = VarUInt();
        if (!ok_ || n > max) return Fail(), 0;
        return static_cast<size_t>(n);
    }

    const uint8_t* Bytes(size_t n) {
        if (!ok_ || n > remaining()) return Fail(), nullptr;
        const uint8_t* start = p_;
        p_ += n;
        return start;
    }

    // A string of at most kMaxStringBytes (a name, a unit, a metadata key or value: never large).
    bool String(std::wstring& out) {
        size_t n = Count(remaining() < kMaxStringBytes ? remaining() : kMaxStringBytes);
        const uint8_t* bytes = Bytes(n);
        if (!ok_) return false;
        out.clear();
        if (n == 0) return true;
        if (n > INT32_MAX) return Fail(), false;
        int wide = MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, reinterpret_cast<const char*>(bytes), static_cast<int>(n), nullptr, 0);
        if (wide <= 0) return Fail(), false;
        out.resize(static_cast<size_t>(wide));
        MultiByteToWideChar(CP_UTF8, MB_ERR_INVALID_CHARS, reinterpret_cast<const char*>(bytes), static_cast<int>(n), &out[0], wide);
        return true;
    }

    bool Map(std::vector<std::pair<std::wstring, std::wstring>>& out) {
        // Bounded: a file may not make Explorer hold millions of (even empty) entries.
        size_t n = Count(remaining() / 2 < kMaxMetadataEntries ? remaining() / 2 : kMaxMetadataEntries);
        for (size_t i = 0; ok_ && i < n; i++) {
            std::wstring key, value;
            if (!String(key) || !String(value)) return false;
            out.emplace_back(std::move(key), std::move(value));
        }
        return ok_;
    }

private:
    void Fail() { ok_ = false; }

    const uint8_t* p_;
    const uint8_t* end_;
    bool ok_ = true;
};

// Reads `length` bytes at `offset`; false when the file has fewer.
using ReadAt = std::function<bool(uint64_t offset, uint8_t* destination, size_t length)>;

bool Parse(const ReadAt& read, uint64_t file_length, FileInfo& info, std::wstring& error) {
    info = FileInfo();

    // Header.
    uint8_t prefix[kHeaderPrefixSize];
    if (file_length < kHeaderPrefixSize || !read(0, prefix, sizeof prefix)) return error = L"shorter than a ColPack header", false;
    if (std::memcmp(prefix, kHeaderMagic, 8) != 0) return error = L"not a ColPack file", false;
    if (U16(prefix + 8) != kContainerVersion) return error = L"an unknown container version", false;
    if (U16(prefix + 10) != 0) return error = L"unknown header flags", false;
    int64_t body_length = I32(prefix + 12);
    if (body_length < 1 || body_length > kMaxSectionLength) return error = L"a bad header length", false;
    uint64_t data_start = kHeaderPrefixSize + static_cast<uint64_t>(body_length) + 4;
    if (file_length < data_start + kFooterSize) return error = L"the file was cut or not completed", false;

    std::vector<uint8_t> header(static_cast<size_t>(data_start));
    std::memcpy(header.data(), prefix, sizeof prefix);
    if (!read(kHeaderPrefixSize, header.data() + kHeaderPrefixSize, header.size() - kHeaderPrefixSize)) return error = L"the header was cut", false;
    if (Crc32C(header.data(), header.size() - 4) != U32(header.data() + header.size() - 4)) return error = L"the header checksum does not match", false;

    {
        Cursor c(header.data() + kHeaderPrefixSize, static_cast<size_t>(body_length));
        size_t count = c.Count(kMaxColumns);
        if (!c.ok() || count < 1) return error = L"a damaged schema", false;
        info.columns.resize(count);
        for (auto& column : info.columns) {
            c.String(column.name);
            column.type = c.Byte();
            c.String(column.unit);
            c.String(column.text_format);
            if (!c.ok() || column.type < 1 || column.type > 4) return error = L"a damaged schema", false;
        }
        if (!c.Map(info.metadata) || c.remaining() != 0) return error = L"a damaged schema", false;
    }

    // Footer.
    uint8_t footer[kFooterSize];
    if (!read(file_length - kFooterSize, footer, sizeof footer)) return error = L"the footer could not be read", false;
    if (std::memcmp(footer + 24, kFooterMagic, 8) != 0) return error = L"the file was cut or not completed", false;
    int64_t trailer_offset = I64(footer);
    int64_t trailer_length = I32(footer + 8);
    uint32_t trailer_crc = U32(footer + 12);
    info.rows = I64(footer + 16);
    if (trailer_length < 1 || trailer_length > kMaxSectionLength || trailer_offset < static_cast<int64_t>(data_start) ||
        static_cast<uint64_t>(trailer_offset) + static_cast<uint64_t>(trailer_length) != file_length - kFooterSize)
        return error = L"a damaged footer", false;

    std::vector<uint8_t> trailer(static_cast<size_t>(trailer_length));
    if (!read(static_cast<uint64_t>(trailer_offset), trailer.data(), trailer.size())) return error = L"the index could not be read", false;
    if (Crc32C(trailer.data(), trailer.size()) != trailer_crc) return error = L"the index checksum does not match", false;

    Cursor c(trailer.data(), trailer.size());
    size_t count = c.Count(trailer.size() / kIndexEntrySize);
    if (!c.ok()) return error = L"a damaged index", false;
    int64_t expected_offset = static_cast<int64_t>(data_start), total = 0;
    for (size_t i = 0; i < count; i++) {
        const uint8_t* e = c.Bytes(kIndexEntrySize);
        if (!e) return error = L"a damaged index", false;
        int64_t offset = I64(e), length = I32(e + 8), rows = I32(e + 12), first = I64(e + 20), last = I64(e + 28);
        uint8_t flags = e[16];
        if (offset != expected_offset || length < kBatchHeaderSize || offset + length > trailer_offset || rows < 1 || rows > kMaxRowsPerBatch ||
            flags > 1 || e[17] || e[18] || e[19] || (flags == 1 ? first > last : (first != 0 || last != 0)))
            return error = L"a damaged index", false;
        if (flags == 1) {
            if (!info.has_key_range || first < info.first_key) info.first_key = first;
            if (!info.has_key_range || last > info.last_key) info.last_key = last;
            info.has_key_range = true;
        }
        expected_offset = offset + length;
        total += rows;
    }
    if (expected_offset != trailer_offset || total != info.rows) return error = L"a damaged index", false;
    if (!c.Map(info.trailer_metadata) || c.remaining() != 0) return error = L"a damaged index", false;
    info.batches = static_cast<int64_t>(count);

    std::wstring bytes = info.TrailerMeta(L"csv.bytes");
    if (!bytes.empty()) {
        int64_t n = 0;
        bool valid = bytes.size() <= 18;
        for (wchar_t ch : bytes) {
            if (ch < L'0' || ch > L'9') valid = false;
            else n = n * 10 + (ch - L'0');
        }
        info.csv_bytes = valid ? n : -1;
    }
    return true;
}

void CivilFromDays(int64_t z, int64_t& y, int& m, int& d) {
    z += 719468;
    int64_t era = (z >= 0 ? z : z - 146096) / 146097;
    int64_t doe = z - era * 146097;
    int64_t yoe = (doe - doe / 1460 + doe / 36524 - doe / 146096) / 365;
    y = yoe + era * 400;
    int64_t doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    int64_t mp = (5 * doy + 2) / 153;
    d = static_cast<int>(doy - (153 * mp + 2) / 5 + 1);
    m = static_cast<int>(mp < 10 ? mp + 3 : mp - 9);
    y += m <= 2 ? 1 : 0;
}

int64_t FloorDiv(int64_t a, int64_t b) { return a / b - ((a % b != 0) && ((a < 0) != (b < 0)) ? 1 : 0); }

} // namespace

uint32_t Crc32C(const uint8_t* data, size_t length) noexcept {
    InitOnceExecuteOnce(&g_table_once, BuildTable, nullptr, nullptr);
    uint32_t crc = 0xFFFFFFFFu;
    while (length >= 8) {
        uint32_t lo = crc ^ U32(data), hi = U32(data + 4);
        crc = g_table[7][lo & 0xFF] ^ g_table[6][(lo >> 8) & 0xFF] ^ g_table[5][(lo >> 16) & 0xFF] ^ g_table[4][lo >> 24] ^
              g_table[3][hi & 0xFF] ^ g_table[2][(hi >> 8) & 0xFF] ^ g_table[1][(hi >> 16) & 0xFF] ^ g_table[0][hi >> 24];
        data += 8;
        length -= 8;
    }
    while (length--) crc = (crc >> 8) ^ g_table[0][(crc ^ *data++) & 0xFF];
    return ~crc;
}

std::wstring FileInfo::Meta(const wchar_t* key) const {
    for (const auto& kv : metadata)
        if (kv.first == key) return kv.second;
    return {};
}

std::wstring FileInfo::TrailerMeta(const wchar_t* key) const {
    for (const auto& kv : trailer_metadata)
        if (kv.first == key) return kv.second;
    return {};
}

bool ReadFileInfo(const wchar_t* path, FileInfo& info, std::wstring& error) noexcept {
    try {
        // Closed on every way out, an exception from Parse included.
        struct Handle {
            HANDLE value;
            ~Handle() {
                if (value != INVALID_HANDLE_VALUE) CloseHandle(value);
            }
        } owner{CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, nullptr, OPEN_EXISTING,
                            FILE_ATTRIBUTE_NORMAL, nullptr)};
        HANDLE file = owner.value;
        if (file == INVALID_HANDLE_VALUE) return error = L"the file cannot be opened", false;

        LARGE_INTEGER size{};
        bool result = false;
        if (GetFileSizeEx(file, &size)) {
            auto read = [file](uint64_t offset, uint8_t* destination, size_t length) {
                while (length > 0) {
                    OVERLAPPED at{};
                    at.Offset = static_cast<DWORD>(offset);
                    at.OffsetHigh = static_cast<DWORD>(offset >> 32);
                    DWORD chunk = length > (1u << 30) ? (1u << 30) : static_cast<DWORD>(length), got = 0;
                    if (!ReadFile(file, destination, chunk, &got, &at) || got == 0) return false;
                    offset += got;
                    destination += got;
                    length -= got;
                }
                return true;
            };
            result = Parse(read, static_cast<uint64_t>(size.QuadPart), info, error);
        } else {
            error = L"the file size cannot be read";
        }
        return result;
    } catch (const std::bad_alloc&) {
        return error = L"out of memory", false;
    } catch (...) {
        return error = L"an unexpected error", false;
    }
}

bool ParseFileInfo(const uint8_t* data, size_t length, FileInfo& info, std::wstring& error) noexcept {
    try {
        auto read = [data, length](uint64_t offset, uint8_t* destination, size_t n) {
            if (offset > length || n > length - offset) return false;
            std::memcpy(destination, data + offset, n);
            return true;
        };
        return Parse(read, length, info, error);
    } catch (...) {
        return error = L"an unexpected error", false;
    }
}

std::wstring KeyText(int64_t value, const ColumnInfo& key) {
    int64_t per_second = 0;
    int digits = 0;
    if (key.type == 1) {
        if (key.unit == L"s") per_second = 1, digits = 0;
        else if (key.unit == L"ms") per_second = 1000, digits = 3;
        else if (key.unit == L"us") per_second = 1000000, digits = 6;
        else if (key.unit == L"100ns") per_second = 10000000, digits = 7;
        else if (key.unit == L"ns") per_second = 1000000000, digits = 9;
    }
    if (per_second == 0) return std::to_wstring(value);

    int64_t seconds = FloorDiv(value, per_second);
    int64_t fraction = value - seconds * per_second;
    int64_t days = FloorDiv(seconds, 86400);
    int64_t second_of_day = seconds - days * 86400;
    int64_t year;
    int month, day;
    CivilFromDays(days, year, month, day);
    if (year < 0 || year > 9999) return std::to_wstring(value);

    wchar_t text[64];
    int n = swprintf_s(text, L"%04lld-%02d-%02d %02lld:%02lld:%02lld", year, month, day, second_of_day / 3600, second_of_day / 60 % 60,
                       second_of_day % 60);
    if (digits > 0 && n > 0) swprintf_s(text + n, 64 - n, L".%0*lld", digits, fraction);
    return text;
}

} // namespace colpack
