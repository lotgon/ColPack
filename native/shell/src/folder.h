#pragma once

#include <windows.h>

namespace colpack {

// A new ColPack folder (not yet initialized with its file's ID list).
HRESULT CreateColPackFolder(REFIID riid, void** result) noexcept;

} // namespace colpack
