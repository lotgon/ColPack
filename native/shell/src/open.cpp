// colpack-open.exe: the program a .colpack file opens with. It shows the file in Explorer as a folder, as a .zip file
// opens: in the Explorer window it was double-clicked in (its active tab), or in a new Explorer window when it was
// started from anywhere else. Windows 11 offers a new extension's files to the programs that registered for it
// ("Select an app"): Explorer itself is never on that list, a program is. The window subsystem: no console flashes.
#include <windows.h>
#include <exdisp.h>
#include <propvarutil.h>
#include <shellapi.h>
#include <shlobj.h>
#include <shlguid.h>
#include <strsafe.h>

namespace {

void Fail(const wchar_t* file, const wchar_t* what, HRESULT hr) {
    wchar_t text[1200];
    StringCchPrintfW(text, ARRAYSIZE(text), L"Cannot open %.900s as a folder: %s (0x%08X).", file, what, static_cast<unsigned>(hr));
    MessageBoxW(nullptr, text, L"ColPack", MB_OK | MB_ICONERROR);
}

// The active tab of the Explorer window that is in front, or null: Explorer starts this program from its window,
// which stays in front (this program has no window of its own).
IWebBrowser2* ForegroundExplorerTab() {
    HWND front = GetForegroundWindow();
    if (!front) return nullptr;
    IShellWindows* windows = nullptr;
    if (FAILED(CoCreateInstance(CLSID_ShellWindows, nullptr, CLSCTX_ALL, IID_PPV_ARGS(&windows)))) return nullptr;

    IWebBrowser2* found = nullptr;
    long count = 0;
    windows->get_Count(&count);
    for (long i = 0; i < count && !found; ++i) {
        VARIANT index;
        index.vt = VT_I4;
        index.lVal = i;
        IDispatch* dispatch = nullptr;
        if (windows->Item(index, &dispatch) != S_OK || !dispatch) continue;
        IWebBrowser2* browser = nullptr;
        if (SUCCEEDED(dispatch->QueryInterface(IID_PPV_ARGS(&browser)))) {
            SHANDLE_PTR top = 0;
            bool match = SUCCEEDED(browser->get_HWND(&top)) && reinterpret_cast<HWND>(top) == front;
            // One window holds several tabs: the active one is the tab whose own window is visible.
            if (match) {
                match = false;
                IServiceProvider* services = nullptr;
                if (SUCCEEDED(browser->QueryInterface(IID_PPV_ARGS(&services)))) {
                    IShellBrowser* shellBrowser = nullptr;
                    if (SUCCEEDED(services->QueryService(SID_STopLevelBrowser, IID_PPV_ARGS(&shellBrowser)))) {
                        HWND tab = nullptr;
                        match = SUCCEEDED(shellBrowser->GetWindow(&tab)) && tab && IsWindowVisible(tab);
                        shellBrowser->Release();
                    }
                    services->Release();
                }
            }
            if (match)
                found = browser;
            else
                browser->Release();
        }
        dispatch->Release();
    }
    windows->Release();
    return found;
}

HRESULT NavigateTab(IWebBrowser2* tab, PCIDLIST_ABSOLUTE item) {
    VARIANT target;
    HRESULT hr = InitVariantFromBuffer(item, ILGetSize(item), &target);
    if (FAILED(hr)) return hr;
    VARIANT empty;
    VariantInit(&empty);
    hr = tab->Navigate2(&target, &empty, &empty, &empty, &empty);
    VariantClear(&target);
    return hr;
}

} // namespace

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int) {
    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!argv) return 2;
    if (argc != 2) {
        LocalFree(argv);
        MessageBoxW(nullptr, L"Usage: colpack-open <file.colpack>", L"ColPack", MB_OK | MB_ICONINFORMATION);
        return 2;
    }
    const wchar_t* file = argv[1];

    int exitCode = 1;
    if (SUCCEEDED(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE))) {
        PIDLIST_ABSOLUTE item = nullptr;
        SFGAOF attributes = SFGAO_FOLDER;
        HRESULT hr = SHParseDisplayName(file, nullptr, &item, attributes, &attributes);
        if (FAILED(hr)) {
            Fail(file, L"the file is not found", hr);
        } else if (!(attributes & SFGAO_FOLDER)) {
            // Without the folder registration Explorer would open the file with this program again.
            Fail(file, L"colpack-shell.dll is not registered (run 'colpack shell install')", E_NOINTERFACE);
        } else {
            IWebBrowser2* tab = ForegroundExplorerTab();
            if (tab) {
                hr = NavigateTab(tab, item);
                tab->Release();
            } else {
                hr = E_FAIL;
            }
            if (FAILED(hr)) {
                // A new Explorer window: Explorer parses the path and, the file being a folder, browses into it.
                wchar_t args[2 * MAX_PATH];
                StringCchPrintfW(args, ARRAYSIZE(args), L"\"%s\"", file);
                SHELLEXECUTEINFOW info = {sizeof(info)};
                info.fMask = SEE_MASK_NOASYNC | SEE_MASK_FLAG_NO_UI;
                info.lpFile = L"explorer.exe";
                info.lpParameters = args;
                info.nShow = SW_SHOWNORMAL;
                hr = ShellExecuteExW(&info) ? S_OK : HRESULT_FROM_WIN32(GetLastError());
            }
            if (SUCCEEDED(hr))
                exitCode = 0;
            else
                Fail(file, L"Explorer did not open it", hr);
        }
        CoTaskMemFree(item);
        CoUninitialize();
    }
    LocalFree(argv);
    return exitCode;
}
