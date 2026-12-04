// The DLL's own state: its handle, the count of live objects (for DllCanUnloadNow) and its class id.
#pragma once

#include <windows.h>

#include <string>

namespace colpack {

// {A6EEECB5-20AA-44D7-8EF5-8B22F3966D11}: the ColPack folder (a .colpack file browsed as a folder).
extern const CLSID CLSID_ColPackFolder;

extern HMODULE g_module;

void ModuleAddRef();
void ModuleRelease();
bool ModuleInUse();

// colpack.exe next to this DLL.
std::wstring ColpackExePath();

} // namespace colpack
