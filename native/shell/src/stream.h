// A read-only IStream over the CSV of a .colpack file: the bytes come from "colpack.exe unpack <file>" in a child
// process, so the codec never runs inside Explorer. A child that fails or ends early makes Read fail
// (STG_E_READFAULT): a copy is never silently cut short.
#pragma once

#include <windows.h>
#include <objidl.h>

#include <string>

namespace colpack {

// `size` is the CSV's length (-1 when unknown); `name` the name Stat reports; `modified` the file's write time.
HRESULT CreateUnpackStream(const std::wstring& colpack_exe, const std::wstring& file, const std::wstring& name, int64_t size,
                           const FILETIME& modified, REFIID riid, void** result) noexcept;

} // namespace colpack
