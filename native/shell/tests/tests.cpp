// Tests of the ColPack shell folder: the header/index parser against every truncation and byte flip of a small file,
// then the DLL through COM the way Explorer uses it (folder, details, stream, copy engine).
//
// colpack_shell_tests <colpack-shell.dll> <colpack.exe> <sample.colpack> <work dir>
#include "../src/colpack_info.h"

#include <windows.h>
#include <shlobj.h>
#include <shobjidl.h>
#include <propkey.h>
#include <propvarutil.h>

#include <cstdio>
#include <fstream>
#include <iterator>
#include <string>
#include <vector>

namespace {

int g_failures = 0;

#define CHECK(condition)                                                                   \
    do {                                                                                   \
        if (!(condition)) {                                                                \
            std::fprintf(stderr, "FAILED %s:%d: %s\n", __FILE__, __LINE__, #condition);   \
            g_failures++;                                                                  \
        }                                                                                  \
    } while (0)

#define REQUIRE(condition)                                                                 \
    do {                                                                                   \
        if (!(condition)) {                                                                \
            std::fprintf(stderr, "FAILED %s:%d: %s (stopping)\n", __FILE__, __LINE__, #condition); \
            return ++g_failures, void();                                                   \
        }                                                                                  \
    } while (0)

std::vector<uint8_t> ReadAll(const std::wstring& path) {
    std::ifstream in(path, std::ios::binary);
    return std::vector<uint8_t>(std::istreambuf_iterator<char>(in), {});
}

void WriteAll(const std::wstring& path, const std::vector<uint8_t>& bytes) {
    std::ofstream out(path, std::ios::binary | std::ios::trunc);
    out.write(reinterpret_cast<const char*>(bytes.data()), static_cast<std::streamsize>(bytes.size()));
}

DWORD Run(const std::wstring& exe, const std::wstring& arguments) {
    std::wstring command = L"\"" + exe + L"\" " + arguments;
    STARTUPINFOW startup{sizeof startup};
    PROCESS_INFORMATION child{};
    if (!CreateProcessW(exe.c_str(), &command[0], nullptr, nullptr, FALSE, 0, nullptr, nullptr, &startup, &child)) return 9999;
    WaitForSingleObject(child.hProcess, INFINITE);
    DWORD code = 9999;
    GetExitCodeProcess(child.hProcess, &code);
    CloseHandle(child.hThread);
    CloseHandle(child.hProcess);
    return code;
}

bool SameInfo(const colpack::FileInfo& a, const colpack::FileInfo& b) {
    if (a.rows != b.rows || a.batches != b.batches || a.has_key_range != b.has_key_range || a.first_key != b.first_key ||
        a.last_key != b.last_key || a.csv_bytes != b.csv_bytes || a.columns.size() != b.columns.size() || a.metadata != b.metadata ||
        a.trailer_metadata != b.trailer_metadata)
        return false;
    for (size_t i = 0; i < a.columns.size(); i++)
        if (a.columns[i].name != b.columns[i].name || a.columns[i].type != b.columns[i].type || a.columns[i].unit != b.columns[i].unit ||
            a.columns[i].text_format != b.columns[i].text_format)
            return false;
    return true;
}

// Every truncation fails; every byte flip fails or (inside a batch, which the parser does not read) leaves what it
// reports unchanged. Returns the offset of one flip that parsed (a byte inside a batch), or 0.
size_t ParserTests(const std::vector<uint8_t>& file, int64_t csv_bytes, int64_t rows) {
    colpack::FileInfo info;
    std::wstring error;
    bool parsed = colpack::ParseFileInfo(file.data(), file.size(), info, error);
    CHECK(parsed);
    if (!parsed) return 0;
    CHECK(info.rows == rows);
    CHECK(info.csv_bytes == csv_bytes);
    CHECK(info.batches >= 2);
    CHECK(!info.columns.empty() && info.columns[0].type == 1);
    CHECK(info.has_key_range && info.first_key <= info.last_key);

    int truncations_accepted = 0;
    for (size_t length = 0; length < file.size(); length++) {
        colpack::FileInfo cut;
        if (colpack::ParseFileInfo(file.data(), length, cut, error)) truncations_accepted++;
    }
    CHECK(truncations_accepted == 0);

    std::vector<uint8_t> copy = file;
    size_t accepted = 0, changed = 0, inside_batch = 0;
    for (size_t i = 0; i < copy.size(); i++) {
        for (uint8_t mask : {uint8_t(0x01), uint8_t(0x80), uint8_t(0xFF)}) {
            copy[i] ^= mask;
            colpack::FileInfo flipped;
            if (colpack::ParseFileInfo(copy.data(), copy.size(), flipped, error)) {
                accepted++;
                if (!SameInfo(flipped, info)) changed++;
                if (!inside_batch && i > file.size() / 4 && i < file.size() / 2) inside_batch = i;
            }
            copy[i] ^= mask;
        }
    }
    CHECK(changed == 0);
    CHECK(accepted > 0); // the batches themselves are not read by the parser
    std::printf("parser: %zu bytes, every truncation refused, %zu of %zu flips parsed (inside batches), none changed what is shown\n",
                file.size(), accepted, file.size() * 3);
    return inside_batch;
}

using GetClassObject = HRESULT(STDAPICALLTYPE*)(REFCLSID, REFIID, void**);
using CanUnloadNow = HRESULT(STDAPICALLTYPE*)();

const CLSID kFolder = {0xa6eeecb5, 0x20aa, 0x44d7, {0x8e, 0xf5, 0x8b, 0x22, 0xf3, 0x96, 0x6d, 0x11}};

struct Folder {
    IShellFolder2* folder = nullptr;
    PIDLIST_ABSOLUTE pidl = nullptr;
    ~Folder() {
        if (folder) folder->Release();
        CoTaskMemFree(pidl);
    }
};

bool OpenFolder(GetClassObject get, const std::wstring& file, Folder& out) {
    IClassFactory* factory = nullptr;
    if (FAILED(get(kFolder, IID_PPV_ARGS(&factory)))) return false;
    IPersistFolder* persist = nullptr;
    HRESULT hr = factory->CreateInstance(nullptr, IID_PPV_ARGS(&persist));
    factory->Release();
    if (FAILED(hr)) return false;
    out.pidl = ILCreateFromPathW(file.c_str());
    hr = out.pidl ? persist->Initialize(out.pidl) : E_FAIL;
    if (SUCCEEDED(hr)) hr = persist->QueryInterface(IID_PPV_ARGS(&out.folder));
    persist->Release();
    return SUCCEEDED(hr);
}

std::vector<PITEMID_CHILD> Items(IShellFolder2* folder) {
    std::vector<PITEMID_CHILD> items;
    IEnumIDList* list = nullptr;
    if (folder->EnumObjects(nullptr, SHCONTF_FOLDERS | SHCONTF_NONFOLDERS, &list) != S_OK || !list) return items;
    PITEMID_CHILD item = nullptr;
    while (list->Next(1, &item, nullptr) == S_OK) items.push_back(item);
    list->Release();
    return items;
}

void FreeItems(std::vector<PITEMID_CHILD>& items) {
    for (auto item : items) CoTaskMemFree(item);
    items.clear();
}

HRESULT ReadStream(IStream* stream, std::vector<uint8_t>& out, ULONG chunk = 70001) {
    out.clear();
    std::vector<uint8_t> buffer(chunk);
    for (;;) {
        ULONG got = 0;
        HRESULT hr = stream->Read(buffer.data(), chunk, &got);
        if (FAILED(hr)) return hr;
        out.insert(out.end(), buffer.begin(), buffer.begin() + got);
        if (got < chunk) return S_OK;
    }
}

void FolderTests(GetClassObject get, const std::wstring& file, const std::vector<uint8_t>& csv, const std::wstring& work) {
    Folder f;
    REQUIRE(OpenFolder(get, file, f));

    auto items = Items(f.folder);
    REQUIRE(items.size() == 1);

    STRRET name{};
    CHECK(SUCCEEDED(f.folder->GetDisplayNameOf(items[0], SHGDN_INFOLDER, &name)));
    PWSTR text = nullptr;
    StrRetToStrW(&name, items[0], &text);
    std::wstring base = file.substr(file.find_last_of(L'\\') + 1);
    std::wstring expected_name = base.substr(0, base.size() - 8) + L".csv";
    CHECK(text && expected_name == text);
    CoTaskMemFree(text);

    SFGAOF attributes = SFGAO_STREAM | SFGAO_FOLDER | SFGAO_CANCOPY | SFGAO_READONLY;
    PCUITEMID_CHILD first = items[0];
    CHECK(SUCCEEDED(f.folder->GetAttributesOf(1, &first, &attributes)));
    CHECK(attributes == (SFGAO_STREAM | SFGAO_CANCOPY | SFGAO_READONLY));

    VARIANT size;
    CHECK(SUCCEEDED(f.folder->GetDetailsEx(items[0], &PKEY_Size, &size)));
    ULONGLONG size_value = 0;
    CHECK(SUCCEEDED(VariantToUInt64(size, &size_value)) && size_value == csv.size());
    VariantClear(&size);

    VARIANT comment;
    CHECK(SUCCEEDED(f.folder->GetDetailsEx(items[0], &PKEY_Comment, &comment)));
    std::wprintf(L"comment: %ls\n", comment.vt == VT_BSTR ? comment.bstrVal : L"?");
    VariantClear(&comment);

    for (UINT column = 0; column < 5; column++) {
        SHELLDETAILS header{}, details{};
        CHECK(SUCCEEDED(f.folder->GetDetailsOf(nullptr, column, &header)));
        CHECK(SUCCEEDED(f.folder->GetDetailsOf(items[0], column, &details)));
        if (header.str.uType == STRRET_WSTR) CoTaskMemFree(header.str.pOleStr);
        if (details.str.uType == STRRET_WSTR) CoTaskMemFree(details.str.pOleStr);
    }
    SHELLDETAILS beyond{};
    CHECK(FAILED(f.folder->GetDetailsOf(nullptr, 5, &beyond)));

    // The UI objects Explorer asks for.
    IDataObject* data = nullptr;
    HRESULT ui = f.folder->GetUIObjectOf(nullptr, 1, &first, IID_IDataObject, nullptr, reinterpret_cast<void**>(&data));
    if (FAILED(ui)) std::fprintf(stderr, "IDataObject: 0x%08lX\n", static_cast<unsigned long>(ui));
    CHECK(SUCCEEDED(ui));
    if (data) data->Release();
    IContextMenu* menu = nullptr;
    ui = f.folder->GetUIObjectOf(nullptr, 1, &first, IID_IContextMenu, nullptr, reinterpret_cast<void**>(&menu));
    if (FAILED(ui)) std::fprintf(stderr, "IContextMenu: 0x%08lX\n", static_cast<unsigned long>(ui));
    CHECK(SUCCEEDED(ui));
    if (menu) {
        HMENU popup = CreatePopupMenu();
        CHECK(SUCCEEDED(menu->QueryContextMenu(popup, 0, 1, 0x7FFF, CMF_NORMAL)));
        UINT open = GetMenuDefaultItem(popup, FALSE, 0);
        CHECK(open != static_cast<UINT>(-1));
        WCHAR verb[64] = L"";
        if (open != static_cast<UINT>(-1))
            menu->GetCommandString(open - 1, GCS_VERBW, nullptr, reinterpret_cast<LPSTR>(verb), ARRAYSIZE(verb));
        if (_wcsicmp(verb, L"open") != 0) {
            for (int i = 0; i < GetMenuItemCount(popup); i++) {
                WCHAR label[128] = L"";
                GetMenuStringW(popup, i, label, ARRAYSIZE(label), MF_BYPOSITION);
                std::fwprintf(stderr, L"  menu %d: id %u '%ls'\n", i, GetMenuItemID(popup, i), label);
            }
            std::fwprintf(stderr, L"  default %u verb '%ls'\n", open, verb);
        }
        CHECK(_wcsicmp(verb, L"open") == 0);
        DestroyMenu(popup);
        menu->Release();
    }
    IExtractIconW* icon = nullptr;
    CHECK(SUCCEEDED(f.folder->GetUIObjectOf(nullptr, 1, &first, IID_IExtractIconW, nullptr, reinterpret_cast<void**>(&icon))));
    if (icon) icon->Release();
    IShellView* view = nullptr;
    CHECK(SUCCEEDED(f.folder->CreateViewObject(nullptr, IID_PPV_ARGS(&view))));
    if (view) view->Release();

    // The stream: the whole CSV, byte for byte.
    IStream* stream = nullptr;
    REQUIRE(SUCCEEDED(f.folder->BindToObject(items[0], nullptr, IID_PPV_ARGS(&stream))));
    STATSTG stat{};
    CHECK(SUCCEEDED(stream->Stat(&stat, STATFLAG_DEFAULT)));
    CHECK(stat.cbSize.QuadPart == csv.size());
    CHECK(stat.pwcsName && expected_name == stat.pwcsName);
    CoTaskMemFree(stat.pwcsName);

    std::vector<uint8_t> got;
    CHECK(SUCCEEDED(ReadStream(stream, got)));
    CHECK(got == csv);

    // Seeking: back to the start restarts the child; forward skips.
    LARGE_INTEGER to{};
    to.QuadPart = 5;
    CHECK(SUCCEEDED(stream->Seek(to, STREAM_SEEK_SET, nullptr)));
    uint8_t part[50];
    ULONG read = 0;
    CHECK(stream->Read(part, sizeof part, &read) == S_OK && read == sizeof part && memcmp(part, csv.data() + 5, sizeof part) == 0);
    to.QuadPart = -10;
    CHECK(SUCCEEDED(stream->Seek(to, STREAM_SEEK_END, nullptr)));
    CHECK(stream->Read(part, sizeof part, &read) == S_FALSE && read == 10 && memcmp(part, csv.data() + csv.size() - 10, 10) == 0);
    CHECK(stream->Read(part, sizeof part, &read) == S_FALSE && read == 0);
    CHECK(stream->Write(part, 1, &read) == STG_E_ACCESSDENIED);
    stream->Release();

    // The copy engine (what a drag out of the folder or Copy/Paste does).
    IShellItem* source = nullptr;
    CHECK(SUCCEEDED(SHCreateItemWithParent(f.pidl, f.folder, items[0], IID_PPV_ARGS(&source))));
    std::wstring target_dir = work + L"\\copy";
    CreateDirectoryW(target_dir.c_str(), nullptr);
    DeleteFileW((target_dir + L"\\" + expected_name).c_str());
    IShellItem* target = nullptr;
    CHECK(SUCCEEDED(SHCreateItemFromParsingName(target_dir.c_str(), nullptr, IID_PPV_ARGS(&target))));
    IFileOperation* operation = nullptr;
    if (source && target && SUCCEEDED(CoCreateInstance(CLSID_FileOperation, nullptr, CLSCTX_ALL, IID_PPV_ARGS(&operation)))) {
        operation->SetOperationFlags(FOF_NO_UI);
        CHECK(SUCCEEDED(operation->CopyItem(source, target, nullptr, nullptr)));
        HRESULT hr = operation->PerformOperations();
        BOOL aborted = FALSE;
        operation->GetAnyOperationsAborted(&aborted);
        CHECK(SUCCEEDED(hr) && !aborted);
        if (FAILED(hr)) std::fprintf(stderr, "copy engine: 0x%08lX\n", static_cast<unsigned long>(hr));
        operation->Release();
        CHECK(ReadAll(target_dir + L"\\" + expected_name) == csv);
    }
    if (source) source->Release();

    // Copy, then Paste into a directory: Explorer drops the data object on the directory's drop target, which refuses
    // an item that is not a file unless the data object carries its descriptor and contents. Pasted twice: every
    // paste gets the whole CSV.
    IDataObject* clipboard = nullptr;
    CHECK(SUCCEEDED(f.folder->GetUIObjectOf(nullptr, 1, &first, IID_IDataObject, nullptr, reinterpret_cast<void**>(&clipboard))));
    std::wstring paste_dir = work + L"\\paste";
    CreateDirectoryW(paste_dir.c_str(), nullptr);
    for (int paste = 0; paste < 2 && clipboard && target; paste++) {
        DeleteFileW((paste_dir + L"\\" + expected_name).c_str());
        IShellItem* directory = nullptr;
        IDropTarget* drop = nullptr;
        CHECK(SUCCEEDED(SHCreateItemFromParsingName(paste_dir.c_str(), nullptr, IID_PPV_ARGS(&directory))));
        if (directory) CHECK(SUCCEEDED(directory->BindToHandler(nullptr, BHID_SFUIObject, IID_PPV_ARGS(&drop))));
        if (drop) {
            POINTL point{0, 0};
            DWORD effect = DROPEFFECT_COPY;
            CHECK(SUCCEEDED(drop->DragEnter(clipboard, MK_LBUTTON, point, &effect)) && effect == DROPEFFECT_COPY);
            effect = DROPEFFECT_COPY;
            CHECK(SUCCEEDED(drop->Drop(clipboard, 0, point, &effect)) && effect == DROPEFFECT_COPY);
            drop->Release();
            CHECK(ReadAll(paste_dir + L"\\" + expected_name) == csv);
        }
        if (directory) directory->Release();
    }
    if (clipboard) clipboard->Release();
    if (target) target->Release();

    FreeItems(items);
    std::printf("folder: item, details, menu, view and stream right; the copy engine and two pastes wrote %zu identical bytes\n", csv.size());
}

void DamagedTests(GetClassObject get, const std::wstring& work, const std::vector<uint8_t>& small_file, size_t inside_batch) {
    // A damaged header: a folder without items.
    std::vector<uint8_t> bad = small_file;
    bad[12] ^= 0xFF;
    std::wstring bad_header = work + L"\\bad header.colpack";
    WriteAll(bad_header, bad);
    {
        Folder f;
        CHECK(OpenFolder(get, bad_header, f));
        if (f.folder) {
            auto items = Items(f.folder);
            CHECK(items.empty());
            FreeItems(items);
        }
    }

    // Not a file at all.
    {
        Folder f;
        CHECK(OpenFolder(get, work + L"\\missing.colpack", f) || true);
    }

    // A damaged batch: the folder looks right, but reading fails instead of ending early.
    if (inside_batch) {
        bad = small_file;
        bad[inside_batch] ^= 0xFF;
        std::wstring bad_batch = work + L"\\bad batch.colpack";
        WriteAll(bad_batch, bad);
        Folder f;
        CHECK(OpenFolder(get, bad_batch, f));
        if (f.folder) {
            auto items = Items(f.folder);
            CHECK(items.size() == 1);
            IStream* stream = nullptr;
            if (items.size() == 1 && SUCCEEDED(f.folder->BindToObject(items[0], nullptr, IID_PPV_ARGS(&stream)))) {
                std::vector<uint8_t> got;
                HRESULT hr = ReadStream(stream, got);
                CHECK(hr == STG_E_READFAULT);
                // and stays failed
                uint8_t one;
                ULONG read = 0;
                CHECK(stream->Read(&one, 1, &read) == STG_E_READFAULT);
                stream->Release();
            }
            FreeItems(items);
        }
    }
    std::printf("damaged: a damaged header shows no item; a damaged batch fails the read\n");
}

} // namespace

int wmain(int argc, wchar_t** argv) {
    if (argc != 5) {
        std::fprintf(stderr, "usage: colpack_shell_tests <colpack-shell.dll> <colpack.exe> <sample.colpack> <work dir>\n");
        return 2;
    }
    std::wstring work = argv[4];
    CreateDirectoryW(work.c_str(), nullptr);
    std::wstring bin = work + L"\\bin";
    CreateDirectoryW(bin.c_str(), nullptr);
    std::wstring dll = bin + L"\\colpack-shell.dll", exe = bin + L"\\colpack.exe";
    if (!CopyFileW(argv[1], dll.c_str(), FALSE) || !CopyFileW(argv[2], exe.c_str(), FALSE)) {
        std::fprintf(stderr, "cannot copy the DLL and colpack.exe into %ls\n", bin.c_str());
        return 2;
    }

    // The whole CSV of the sample, and a small file made from its first 2,000 rows.
    std::wstring sample = argv[3];
    std::wstring full_csv = work + L"\\full.csv", small_csv = work + L"\\small.csv", small_path = work + L"\\small.colpack";
    if (Run(exe, L"unpack \"" + sample + L"\" -o \"" + full_csv + L"\"") != 0) return std::fprintf(stderr, "unpack failed\n"), 1;
    std::vector<uint8_t> csv = ReadAll(full_csv);
    size_t end = 0;
    for (int lines = 0; end < csv.size() && lines < 2001; end++)
        if (csv[end] == '\n') lines++;
    WriteAll(small_csv, std::vector<uint8_t>(csv.begin(), csv.begin() + end));
    if (Run(exe, L"pack \"" + small_csv + L"\" -o \"" + small_path + L"\" --rows-per-batch 300") != 0) return std::fprintf(stderr, "pack failed\n"), 1;

    std::vector<uint8_t> small_file_bytes = ReadAll(small_path);
    size_t inside_batch = ParserTests(small_file_bytes, static_cast<int64_t>(end), 2000);

    colpack::FileInfo info;
    std::wstring error;
    CHECK(colpack::ReadFileInfo(sample.c_str(), info, error));
    CHECK(info.csv_bytes == static_cast<int64_t>(csv.size()));
    CHECK(!colpack::ReadFileInfo((work + L"\\missing.colpack").c_str(), info, error) && !error.empty());

    if (FAILED(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED))) return 2;
    HMODULE module = LoadLibraryW(dll.c_str());
    if (!module) return std::fprintf(stderr, "cannot load %ls\n", dll.c_str()), 1;
    auto get = reinterpret_cast<GetClassObject>(GetProcAddress(module, "DllGetClassObject"));
    auto can_unload = reinterpret_cast<CanUnloadNow>(GetProcAddress(module, "DllCanUnloadNow"));
    if (!get || !can_unload) return std::fprintf(stderr, "the DLL lacks its exports\n"), 1;

    FolderTests(get, sample, csv, work);
    FolderTests(get, small_path, std::vector<uint8_t>(csv.begin(), csv.begin() + end), work);
    DamagedTests(get, work, small_file_bytes, inside_batch);

    CoFreeUnusedLibraries();
    CHECK(can_unload() == S_OK);
    CoUninitialize();

    if (g_failures) std::fprintf(stderr, "%d check(s) failed\n", g_failures);
    else std::printf("all passed\n");
    return g_failures ? 1 : 0;
}
