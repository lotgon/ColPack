// The ColPack folder: Explorer browses a .colpack file as a folder holding one read-only item, the CSV it was packed
// from. Its size, rows and period come from the file's header and index; its bytes come from a child process
// (stream.cpp). Every method catches everything: nothing thrown here may reach Explorer.
#include "folder.h"

#include "colpack_info.h"
#include "module.h"
#include "stream.h"

#include <shlobj.h>
#include <shlwapi.h>
#include <shobjidl.h>
#include <propkey.h>
#include <propvarutil.h>
#include <strsafe.h>

#include <new>
#include <string>
#include <vector>

namespace colpack {
namespace {

// The ID of the one item: a signature, then its name.
#pragma pack(push, 1)
struct ItemId {
    USHORT cb;
    DWORD signature;
    WCHAR name[1];
};
#pragma pack(pop)

constexpr DWORD kSignature = 0x314B5043; // "CPK1"
constexpr UINT kOpenCommand = 0;

// The item's name, when `pidl` is one of ours (and nothing beyond its first ID is read); null otherwise.
const WCHAR* ItemName(PCUIDLIST_RELATIVE pidl) {
    if (!pidl) return nullptr;
    const auto* id = reinterpret_cast<const ItemId*>(pidl);
    const USHORT header = offsetof(ItemId, name);
    if (id->cb < header + sizeof(WCHAR) * 2 || (id->cb - header) % sizeof(WCHAR) != 0 || id->signature != kSignature) return nullptr;
    size_t chars = (id->cb - header) / sizeof(WCHAR);
    if (id->name[chars - 1] != L'\0') return nullptr;
    return id->name;
}

PITEMID_CHILD CreateItemId(const std::wstring& name) {
    size_t bytes = offsetof(ItemId, name) + (name.size() + 1) * sizeof(WCHAR);
    if (bytes > 0xFFF0) return nullptr;
    auto* id = static_cast<ItemId*>(CoTaskMemAlloc(bytes + sizeof(USHORT)));
    if (!id) return nullptr;
    id->cb = static_cast<USHORT>(bytes);
    id->signature = kSignature;
    memcpy(id->name, name.c_str(), (name.size() + 1) * sizeof(WCHAR));
    *reinterpret_cast<USHORT*>(reinterpret_cast<BYTE*>(id) + bytes) = 0; // the terminating empty ID
    return reinterpret_cast<PITEMID_CHILD>(id);
}

HRESULT SetString(STRRET* out, const std::wstring& text) {
    out->uType = STRRET_WSTR;
    return SHStrDupW(text.c_str(), &out->pOleStr);
}

std::wstring GroupedNumber(int64_t value) {
    std::wstring digits = std::to_wstring(value), out;
    int count = 0;
    for (auto it = digits.rbegin(); it != digits.rend(); ++it) {
        if (count && count % 3 == 0 && *it != L'-') out.insert(out.begin(), L',');
        out.insert(out.begin(), *it);
        count++;
    }
    return out;
}

struct Column {
    const PROPERTYKEY* key;
    const wchar_t* title;
    int format;
    int width;
    SHCOLSTATEF state;
};

const Column kColumns[] = {
    {&PKEY_ItemNameDisplay, L"Name", LVCFMT_LEFT, 30, SHCOLSTATE_TYPE_STR | SHCOLSTATE_ONBYDEFAULT},
    {&PKEY_Size, L"Size", LVCFMT_RIGHT, 12, SHCOLSTATE_TYPE_INT | SHCOLSTATE_ONBYDEFAULT},
    {&PKEY_ItemTypeText, L"Type", LVCFMT_LEFT, 20, SHCOLSTATE_TYPE_STR | SHCOLSTATE_ONBYDEFAULT},
    {&PKEY_DateModified, L"Date modified", LVCFMT_LEFT, 20, SHCOLSTATE_TYPE_DATE | SHCOLSTATE_ONBYDEFAULT},
    {&PKEY_Comment, L"Rows and period", LVCFMT_LEFT, 60, SHCOLSTATE_TYPE_STR | SHCOLSTATE_ONBYDEFAULT},
};

class ItemEnum final : public IEnumIDList {
public:
    explicit ItemEnum(std::wstring name) : name_(std::move(name)) { ModuleAddRef(); }
    ~ItemEnum() { ModuleRelease(); }

    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
        static const QITAB table[] = {QITABENT(ItemEnum, IEnumIDList), {}};
        return QISearch(this, table, riid, ppv);
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&refs_); }
    IFACEMETHODIMP_(ULONG) Release() override {
        ULONG refs = InterlockedDecrement(&refs_);
        if (!refs) delete this;
        return refs;
    }

    IFACEMETHODIMP Next(ULONG count, PITEMID_CHILD* items, ULONG* fetched) override {
        if (fetched) *fetched = 0;
        if (!items || (count > 1 && !fetched)) return E_POINTER;
        if (count == 0) return S_OK;
        if (done_ || name_.empty()) return S_FALSE;
        items[0] = CreateItemId(name_);
        if (!items[0]) return E_OUTOFMEMORY;
        done_ = true;
        if (fetched) *fetched = 1;
        return count == 1 ? S_OK : S_FALSE;
    }
    IFACEMETHODIMP Skip(ULONG count) override {
        if (count == 0) return S_OK;
        bool had = !done_ && !name_.empty();
        done_ = true;
        return had && count == 1 ? S_OK : S_FALSE;
    }
    IFACEMETHODIMP Reset() override {
        done_ = false;
        return S_OK;
    }
    IFACEMETHODIMP Clone(IEnumIDList** result) override {
        if (!result) return E_POINTER;
        auto* copy = new (std::nothrow) ItemEnum(name_);
        if (!copy) return (*result = nullptr), E_OUTOFMEMORY;
        copy->done_ = done_;
        *result = copy;
        return S_OK;
    }

private:
    LONG refs_ = 1;
    std::wstring name_; // empty: no item (a damaged file)
    bool done_ = false;
};

class Folder final : public IShellFolder2, public IPersistFolder2 {
public:
    Folder() { ModuleAddRef(); }
    ~Folder() {
        CoTaskMemFree(pidl_);
        ModuleRelease();
    }

    // IUnknown
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
        static const QITAB table[] = {
            QITABENT(Folder, IShellFolder2),
            QITABENTMULTI(Folder, IShellFolder, IShellFolder2),
            QITABENT(Folder, IPersistFolder2),
            QITABENTMULTI(Folder, IPersistFolder, IPersistFolder2),
            QITABENTMULTI(Folder, IPersist, IPersistFolder2),
            {},
        };
        return QISearch(this, table, riid, ppv);
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&refs_); }
    IFACEMETHODIMP_(ULONG) Release() override {
        ULONG refs = InterlockedDecrement(&refs_);
        if (!refs) delete this;
        return refs;
    }

    // IPersist
    IFACEMETHODIMP GetClassID(CLSID* clsid) override {
        if (!clsid) return E_POINTER;
        *clsid = CLSID_ColPackFolder;
        return S_OK;
    }

    // IPersistFolder: reads the file's header and index once; a file that cannot be read is a folder without items.
    IFACEMETHODIMP Initialize(PCIDLIST_ABSOLUTE pidl) override {
        try {
            if (!pidl) return E_INVALIDARG;
            CoTaskMemFree(pidl_);
            pidl_ = ILCloneFull(pidl);
            if (!pidl_) return E_OUTOFMEMORY;

            valid_ = false;
            path_.clear();
            WCHAR path[MAX_PATH * 4];
            if (!SHGetPathFromIDListEx(pidl, path, ARRAYSIZE(path), GPFIDL_DEFAULT)) return S_OK;
            path_ = path;

            WIN32_FILE_ATTRIBUTE_DATA attributes{};
            if (GetFileAttributesExW(path, GetFileExInfoStandard, &attributes)) modified_ = attributes.ftLastWriteTime;

            std::wstring error;
            valid_ = ReadFileInfo(path, info_, error);

            std::wstring base = PathFindFileNameW(path);
            const wchar_t* extension = PathFindExtensionW(base.c_str());
            if (*extension && _wcsicmp(extension, L".colpack") == 0) base.resize(base.size() - wcslen(extension));
            item_name_ = base + L".csv";
            return S_OK;
        } catch (...) {
            valid_ = false;
            return S_OK;
        }
    }

    // IPersistFolder2
    IFACEMETHODIMP GetCurFolder(PIDLIST_ABSOLUTE* pidl) override {
        if (!pidl) return E_POINTER;
        *pidl = pidl_ ? ILCloneFull(pidl_) : nullptr;
        return *pidl ? S_OK : (pidl_ ? E_OUTOFMEMORY : S_FALSE);
    }

    // IShellFolder
    IFACEMETHODIMP ParseDisplayName(HWND, IBindCtx*, LPWSTR name, ULONG* eaten, PIDLIST_RELATIVE* pidl, ULONG* attributes) override {
        try {
            if (!name || !pidl) return E_INVALIDARG;
            *pidl = nullptr;
            if (!valid_ || _wcsicmp(name, item_name_.c_str()) != 0) return HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND);
            *pidl = reinterpret_cast<PIDLIST_RELATIVE>(CreateItemId(item_name_));
            if (!*pidl) return E_OUTOFMEMORY;
            if (eaten) *eaten = static_cast<ULONG>(wcslen(name));
            if (attributes) *attributes &= ItemAttributes();
            return S_OK;
        } catch (...) {
            return E_UNEXPECTED;
        }
    }

    IFACEMETHODIMP EnumObjects(HWND, SHCONTF flags, IEnumIDList** result) override {
        if (!result) return E_POINTER;
        // The one item is not a folder: none for a request of folders only.
        bool items = (flags & SHCONTF_NONFOLDERS) != 0;
        auto* list = new (std::nothrow) ItemEnum(valid_ && items ? item_name_ : std::wstring());
        if (!list) return (*result = nullptr), E_OUTOFMEMORY;
        *result = list;
        return S_OK;
    }

    IFACEMETHODIMP BindToObject(PCUIDLIST_RELATIVE pidl, IBindCtx*, REFIID riid, void** result) override {
        try {
            if (!result) return E_POINTER;
            *result = nullptr;
            if (!IsOurItem(pidl)) return E_INVALIDARG;
            if (riid == IID_IStream || riid == IID_ISequentialStream) return OpenStream(riid, result);
            return E_NOINTERFACE; // the item is not a folder
        } catch (...) {
            return E_UNEXPECTED;
        }
    }

    IFACEMETHODIMP BindToStorage(PCUIDLIST_RELATIVE pidl, IBindCtx* context, REFIID riid, void** result) override {
        return BindToObject(pidl, context, riid, result);
    }

    IFACEMETHODIMP CompareIDs(LPARAM, PCUIDLIST_RELATIVE a, PCUIDLIST_RELATIVE b) override {
        const WCHAR* x = ItemName(a);
        const WCHAR* y = ItemName(b);
        if (!x || !y) return E_INVALIDARG;
        int order = _wcsicmp(x, y);
        return MAKE_HRESULT(SEVERITY_SUCCESS, 0, static_cast<USHORT>(order < 0 ? -1 : order > 0 ? 1 : 0));
    }

    IFACEMETHODIMP CreateViewObject(HWND, REFIID riid, void** result) override {
        if (!result) return E_POINTER;
        *result = nullptr;
        if (riid == IID_IShellView) {
            SFV_CREATE create{sizeof create};
            create.pshf = static_cast<IShellFolder2*>(this);
            IShellView* view = nullptr;
            HRESULT hr = SHCreateShellFolderView(&create, &view);
            if (FAILED(hr)) return hr;
            hr = view->QueryInterface(riid, result);
            view->Release();
            return hr;
        }
        return E_NOINTERFACE; // read-only: no drop target, no background menu
    }

    IFACEMETHODIMP GetAttributesOf(UINT count, PCUITEMID_CHILD_ARRAY items, SFGAOF* attributes) override {
        if (!attributes) return E_POINTER;
        if (count == 0) {
            *attributes &= SFGAO_FOLDER | SFGAO_BROWSABLE;
            return S_OK;
        }
        if (!items) return E_POINTER;
        for (UINT i = 0; i < count; i++)
            if (!IsOurItem(items[i])) return E_INVALIDARG;
        *attributes &= ItemAttributes();
        return S_OK;
    }

    IFACEMETHODIMP GetUIObjectOf(HWND window, UINT count, PCUITEMID_CHILD_ARRAY items, REFIID riid, UINT*, void** result) override {
        try {
            if (!result) return E_POINTER;
            *result = nullptr;
            if (count == 0 || !items) return E_INVALIDARG;
            for (UINT i = 0; i < count; i++)
                if (!IsOurItem(items[i])) return E_INVALIDARG;

            if (riid == IID_IDataObject)
                return SHCreateDataObject(pidl_, count, items, nullptr, riid, result);

            if (riid == IID_IContextMenu || riid == IID_IContextMenu2 || riid == IID_IContextMenu3) {
                IContextMenu* menu = nullptr;
                HRESULT hr = CDefFolderMenu_Create2(pidl_, window, count, items, static_cast<IShellFolder2*>(this), MenuCallback, 0, nullptr, &menu);
                if (FAILED(hr)) return hr;
                hr = menu->QueryInterface(riid, result);
                menu->Release();
                return hr;
            }

            if (riid == IID_IExtractIconW) {
                // The icon of a CSV file.
                std::wstring name = L"x.csv";
                return SHCreateFileExtractIconW(name.c_str(), FILE_ATTRIBUTE_NORMAL, riid, result);
            }

            return E_NOINTERFACE;
        } catch (...) {
            return E_UNEXPECTED;
        }
    }

    IFACEMETHODIMP GetDisplayNameOf(PCUITEMID_CHILD pidl, SHGDNF flags, STRRET* name) override {
        try {
            if (!name) return E_POINTER;
            const WCHAR* item = ItemName(pidl);
            if (!item) return E_INVALIDARG;
            if ((flags & SHGDN_FORPARSING) && !(flags & SHGDN_INFOLDER)) {
                // The full parsing name: the file's path, then the item (as zip folders do).
                if (path_.empty()) return E_FAIL;
                return SetString(name, path_ + L"\\" + item);
            }
            return SetString(name, item);
        } catch (...) {
            return E_UNEXPECTED;
        }
    }

    IFACEMETHODIMP SetNameOf(HWND, PCUITEMID_CHILD, LPCWSTR, SHGDNF, PITEMID_CHILD* result) override {
        if (result) *result = nullptr;
        return E_ACCESSDENIED; // read-only
    }

    // IShellFolder2
    IFACEMETHODIMP GetDefaultSearchGUID(GUID*) override { return E_NOTIMPL; }
    IFACEMETHODIMP EnumSearches(IEnumExtraSearch** result) override {
        if (result) *result = nullptr;
        return E_NOTIMPL;
    }
    IFACEMETHODIMP GetDefaultColumn(DWORD, ULONG* sort, ULONG* display) override {
        if (sort) *sort = 0;
        if (display) *display = 0;
        return S_OK;
    }
    IFACEMETHODIMP GetDefaultColumnState(UINT column, SHCOLSTATEF* state) override {
        if (!state) return E_POINTER;
        if (column >= ARRAYSIZE(kColumns)) return E_INVALIDARG;
        *state = kColumns[column].state;
        return S_OK;
    }

    IFACEMETHODIMP GetDetailsEx(PCUITEMID_CHILD pidl, const PROPERTYKEY* key, VARIANT* value) override {
        try {
            if (!key || !value) return E_POINTER;
            VariantInit(value);
            if (!IsOurItem(pidl)) return E_INVALIDARG;
            const PROPERTYKEY& k = *key;
            if (k == PKEY_ItemNameDisplay || k == PKEY_ItemName || k == PKEY_FileName) return InitVariantFromString(item_name_.c_str(), value);
            if (k == PKEY_Size) {
                if (info_.csv_bytes < 0) return E_FAIL;
                return InitVariantFromUInt64(static_cast<ULONGLONG>(info_.csv_bytes), value);
            }
            if (k == PKEY_ItemTypeText) return InitVariantFromString(TypeText().c_str(), value);
            if (k == PKEY_DateModified) return InitVariantFromFileTime(&modified_, value);
            if (k == PKEY_Comment) return InitVariantFromString(Summary().c_str(), value);
            if (k == PKEY_FileAttributes) return InitVariantFromUInt32(FILE_ATTRIBUTE_READONLY, value);
            if (k == PKEY_ItemType || k == PKEY_FileExtension) return InitVariantFromString(L".csv", value);
            return E_FAIL;
        } catch (...) {
            return E_UNEXPECTED;
        }
    }

    IFACEMETHODIMP GetDetailsOf(PCUITEMID_CHILD pidl, UINT column, SHELLDETAILS* details) override {
        try {
            if (!details) return E_POINTER;
            if (column >= ARRAYSIZE(kColumns)) return E_FAIL;
            const Column& c = kColumns[column];
            details->fmt = c.format;
            details->cxChar = c.width;
            if (!pidl) return SetString(&details->str, c.title);
            if (!IsOurItem(pidl)) return E_INVALIDARG;

            std::wstring text;
            switch (column) {
                case 0: text = item_name_; break;
                case 1:
                    if (info_.csv_bytes >= 0) {
                        WCHAR size[64];
                        if (SUCCEEDED(StrFormatByteSizeEx(static_cast<ULONGLONG>(info_.csv_bytes), SFBS_FLAGS_ROUND_TO_NEAREST_DISPLAYED_DIGIT, size, ARRAYSIZE(size))))
                            text = size;
                    }
                    break;
                case 2: text = TypeText(); break;
                case 3: {
                    WCHAR date[128];
                    DWORD flags = FDTF_DEFAULT;
                    if (SHFormatDateTimeW(&modified_, &flags, date, ARRAYSIZE(date)) > 0) text = date;
                    break;
                }
                default: text = Summary(); break;
            }
            return SetString(&details->str, text);
        } catch (...) {
            return E_UNEXPECTED;
        }
    }

    IFACEMETHODIMP MapColumnToSCID(UINT column, PROPERTYKEY* key) override {
        if (!key) return E_POINTER;
        if (column >= ARRAYSIZE(kColumns)) return E_FAIL;
        *key = *kColumns[column].key;
        return S_OK;
    }

private:
    static SFGAOF ItemAttributes() { return SFGAO_CANCOPY | SFGAO_STREAM | SFGAO_READONLY; }

    bool IsOurItem(PCUIDLIST_RELATIVE pidl) const {
        const WCHAR* name = ItemName(pidl);
        return name && valid_ && _wcsicmp(name, item_name_.c_str()) == 0;
    }

    HRESULT OpenStream(REFIID riid, void** result) const {
        return CreateUnpackStream(ColpackExePath(), path_, item_name_, info_.csv_bytes, modified_, riid, result);
    }

    std::wstring TypeText() const {
        WCHAR text[256];
        DWORD length = ARRAYSIZE(text);
        if (SUCCEEDED(AssocQueryStringW(ASSOCF_NONE, ASSOCSTR_FRIENDLYDOCNAME, L".csv", nullptr, text, &length))) return text;
        return L"CSV file";
    }

    // "3,153,668 rows, 2022-01-03 00:00:00.123 … 2022-01-31 21:59:59.950 UTC, 49 batches"
    std::wstring Summary() const {
        std::wstring text = GroupedNumber(info_.rows) + L" rows";
        if (info_.has_key_range && !info_.columns.empty()) {
            const ColumnInfo& key = info_.columns[0];
            text += L", " + KeyText(info_.first_key, key) + L" … " + KeyText(info_.last_key, key);
            if (key.type == 1) text += L" UTC";
        }
        text += L", " + GroupedNumber(info_.batches) + (info_.batches == 1 ? L" batch" : L" batches");
        return text;
    }

    // The context menu of the item: Open (the default: the CSV unpacked into %TEMP% opens in its program), then the
    // shell's own entries (Copy, Properties).
    static HRESULT CALLBACK MenuCallback(IShellFolder* folder, HWND window, IDataObject*, UINT message, WPARAM wparam, LPARAM lparam) {
        try {
            switch (message) {
                case DFM_MERGECONTEXTMENU: {
                    auto* info = reinterpret_cast<QCMINFO*>(lparam);
                    if (!info || !info->hmenu) return S_OK;
                    UINT id = info->idCmdFirst + kOpenCommand;
                    if (id > info->idCmdLast) return S_OK;
                    InsertMenuW(info->hmenu, info->indexMenu, MF_BYPOSITION | MF_STRING, id, L"&Open");
                    SetMenuDefaultItem(info->hmenu, id, FALSE);
                    info->idCmdFirst = id + 1;
                    return S_OK;
                }
                case DFM_INVOKECOMMAND:
                case DFM_INVOKECOMMANDEX:
                    if (wparam != kOpenCommand) return S_FALSE;
                    return static_cast<Folder*>(static_cast<IShellFolder2*>(folder))->OpenInProgram(window);
                case DFM_GETVERBW:
                    if (LOWORD(wparam) != kOpenCommand) return E_NOTIMPL;
                    return StringCchCopyW(reinterpret_cast<LPWSTR>(lparam), HIWORD(wparam), L"open");
                case DFM_GETVERBA:
                    if (LOWORD(wparam) != kOpenCommand) return E_NOTIMPL;
                    return StringCchCopyA(reinterpret_cast<LPSTR>(lparam), HIWORD(wparam), "open");
                case DFM_MAPCOMMANDNAME:
                    if (lparam && _wcsicmp(reinterpret_cast<LPCWSTR>(lparam), L"open") == 0) {
                        *reinterpret_cast<int*>(wparam) = kOpenCommand;
                        return S_OK;
                    }
                    return E_NOTIMPL;
                default:
                    return E_NOTIMPL;
            }
        } catch (...) {
            return E_UNEXPECTED;
        }
    }

    // Runs "colpack.exe shell open <file>" in a console of its own: it unpacks the CSV into %TEMP% and opens it with
    // the program of .csv files; an error stays on that console.
    HRESULT OpenInProgram(HWND window) const {
        std::wstring exe = ColpackExePath();
        if (path_.empty() || GetFileAttributesW(exe.c_str()) == INVALID_FILE_ATTRIBUTES) {
            MessageBoxW(window, L"colpack.exe was not found next to colpack-shell.dll. Run 'colpack shell install' again.", L"ColPack",
                        MB_OK | MB_ICONERROR);
            return HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND);
        }
        std::wstring command = L"\"" + exe + L"\" shell open \"" + path_ + L"\"";
        STARTUPINFOW startup{sizeof startup};
        startup.dwFlags = STARTF_USESHOWWINDOW;
        startup.wShowWindow = SW_SHOWMINNOACTIVE;
        PROCESS_INFORMATION child{};
        if (!CreateProcessW(exe.c_str(), &command[0], nullptr, nullptr, FALSE, CREATE_NEW_CONSOLE, nullptr, nullptr, &startup, &child))
            return HRESULT_FROM_WIN32(GetLastError());
        CloseHandle(child.hThread);
        CloseHandle(child.hProcess);
        return S_OK;
    }

    LONG refs_ = 1;
    PIDLIST_ABSOLUTE pidl_ = nullptr;
    std::wstring path_;
    std::wstring item_name_;
    FileInfo info_;
    FILETIME modified_{};
    bool valid_ = false;
};

} // namespace

HRESULT CreateColPackFolder(REFIID riid, void** result) noexcept {
    if (!result) return E_POINTER;
    *result = nullptr;
    auto* folder = new (std::nothrow) Folder();
    if (!folder) return E_OUTOFMEMORY;
    HRESULT hr = folder->QueryInterface(riid, result);
    folder->Release();
    return hr;
}

} // namespace colpack
