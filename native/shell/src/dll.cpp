// The DLL's entry points: Explorer creates the ColPack folder through DllGetClassObject; registration is done by
// "colpack shell install" (per user, HKCU), not by DllRegisterServer.
#include "folder.h"
#include "module.h"

#include <new>

namespace colpack {

// {A6EEECB5-20AA-44D7-8EF5-8B22F3966D11}
const CLSID CLSID_ColPackFolder = {0xa6eeecb5, 0x20aa, 0x44d7, {0x8e, 0xf5, 0x8b, 0x22, 0xf3, 0x96, 0x6d, 0x11}};

HMODULE g_module = nullptr;

namespace {

LONG g_objects = 0;
LONG g_locks = 0;

class ClassFactory final : public IClassFactory {
public:
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IClassFactory) {
            *ppv = static_cast<IClassFactory*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override {
        ModuleAddRef();
        return 2;
    }
    IFACEMETHODIMP_(ULONG) Release() override {
        ModuleRelease();
        return 1;
    }
    IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** result) override {
        if (!result) return E_POINTER;
        *result = nullptr;
        if (outer) return CLASS_E_NOAGGREGATION;
        return CreateColPackFolder(riid, result);
    }
    IFACEMETHODIMP LockServer(BOOL lock) override {
        if (lock)
            InterlockedIncrement(&g_locks);
        else
            InterlockedDecrement(&g_locks);
        return S_OK;
    }
};

ClassFactory g_factory;

} // namespace

void ModuleAddRef() { InterlockedIncrement(&g_objects); }
void ModuleRelease() { InterlockedDecrement(&g_objects); }
bool ModuleInUse() { return g_objects > 0 || g_locks > 0; }

std::wstring ColpackExePath() {
    std::wstring path(MAX_PATH, L'\0');
    for (;;) {
        DWORD length = GetModuleFileNameW(g_module, &path[0], static_cast<DWORD>(path.size()));
        if (length == 0) return std::wstring();
        if (length < path.size()) {
            path.resize(length);
            break;
        }
        if (path.size() >= 32768) return std::wstring();
        path.resize(path.size() * 2);
    }
    size_t slash = path.find_last_of(L"\\/");
    path.resize(slash == std::wstring::npos ? 0 : slash + 1);
    return path + L"colpack.exe";
}

} // namespace colpack

extern "C" BOOL WINAPI DllMain(HINSTANCE instance, DWORD reason, LPVOID) {
    if (reason == DLL_PROCESS_ATTACH) {
        colpack::g_module = instance;
        DisableThreadLibraryCalls(instance);
    }
    return TRUE;
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, void** result) {
    if (!result) return E_POINTER;
    *result = nullptr;
    if (clsid != colpack::CLSID_ColPackFolder) return CLASS_E_CLASSNOTAVAILABLE;
    return colpack::g_factory.QueryInterface(riid, result);
}

STDAPI DllCanUnloadNow() { return colpack::ModuleInUse() ? S_FALSE : S_OK; }
