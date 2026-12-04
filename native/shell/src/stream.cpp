#include "stream.h"
#include "module.h"

#include <algorithm>
#include <new>

namespace colpack {
namespace {

class UnpackStream final : public IStream {
public:
    UnpackStream(std::wstring exe, std::wstring file, std::wstring name, int64_t size, FILETIME modified)
        : exe_(std::move(exe)), file_(std::move(file)), name_(std::move(name)), size_(size), modified_(modified) {
        ModuleAddRef();
    }

    ~UnpackStream() {
        Stop();
        ModuleRelease();
    }

    // IUnknown
    IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override {
        if (!ppv) return E_POINTER;
        if (riid == IID_IUnknown || riid == IID_IStream || riid == IID_ISequentialStream) {
            *ppv = static_cast<IStream*>(this);
            AddRef();
            return S_OK;
        }
        *ppv = nullptr;
        return E_NOINTERFACE;
    }
    IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&refs_); }
    IFACEMETHODIMP_(ULONG) Release() override {
        ULONG refs = InterlockedDecrement(&refs_);
        if (refs == 0) delete this;
        return refs;
    }

    // ISequentialStream
    IFACEMETHODIMP Read(void* buffer, ULONG count, ULONG* read) override {
        if (read) *read = 0;
        if (!buffer && count) return STG_E_INVALIDPOINTER;
        try {
            HRESULT hr = MoveTo(position_);
            if (FAILED(hr)) return hr;

            ULONG done = 0;
            while (done < count) {
                ULONG got = 0;
                hr = ReadPipe(static_cast<BYTE*>(buffer) + done, count - done, &got);
                if (FAILED(hr)) return hr;
                if (got == 0) break; // the end
                done += got;
            }
            position_ += done;
            if (read) *read = done;
            return done == count ? S_OK : S_FALSE;
        } catch (...) {
            return E_UNEXPECTED;
        }
    }

    IFACEMETHODIMP Write(const void*, ULONG, ULONG* written) override {
        if (written) *written = 0;
        return STG_E_ACCESSDENIED;
    }

    // IStream
    IFACEMETHODIMP Seek(LARGE_INTEGER move, DWORD origin, ULARGE_INTEGER* new_position) override {
        int64_t base;
        switch (origin) {
            case STREAM_SEEK_SET: base = 0; break;
            case STREAM_SEEK_CUR: base = position_; break;
            case STREAM_SEEK_END:
                if (size_ < 0) return STG_E_INVALIDFUNCTION;
                base = size_;
                break;
            default: return STG_E_INVALIDFUNCTION;
        }
        int64_t target = base + move.QuadPart;
        if (target < 0) return STG_E_INVALIDFUNCTION;
        // Only remembered here: Read reaches the position, by skipping forward or by starting the child again.
        position_ = target;
        if (new_position) new_position->QuadPart = static_cast<ULONGLONG>(target);
        return S_OK;
    }

    IFACEMETHODIMP SetSize(ULARGE_INTEGER) override { return STG_E_ACCESSDENIED; }

    IFACEMETHODIMP CopyTo(IStream* target, ULARGE_INTEGER count, ULARGE_INTEGER* read, ULARGE_INTEGER* written) override {
        if (!target) return STG_E_INVALIDPOINTER;
        ULONGLONG total_read = 0, total_written = 0;
        BYTE buffer[64 * 1024];
        HRESULT hr = S_OK;
        while (total_read < count.QuadPart) {
            ULONG want = static_cast<ULONG>(std::min<ULONGLONG>(sizeof buffer, count.QuadPart - total_read)), got = 0;
            hr = Read(buffer, want, &got);
            if (FAILED(hr)) break;
            total_read += got;
            ULONG put = 0;
            if (got) {
                HRESULT w = target->Write(buffer, got, &put);
                total_written += put;
                if (FAILED(w)) { hr = w; break; }
            }
            if (got < want) { hr = S_OK; break; }
        }
        if (read) read->QuadPart = total_read;
        if (written) written->QuadPart = total_written;
        return hr;
    }

    IFACEMETHODIMP Commit(DWORD) override { return S_OK; }
    IFACEMETHODIMP Revert() override { return S_OK; }
    IFACEMETHODIMP LockRegion(ULARGE_INTEGER, ULARGE_INTEGER, DWORD) override { return STG_E_INVALIDFUNCTION; }
    IFACEMETHODIMP UnlockRegion(ULARGE_INTEGER, ULARGE_INTEGER, DWORD) override { return STG_E_INVALIDFUNCTION; }

    IFACEMETHODIMP Stat(STATSTG* stat, DWORD flags) override {
        if (!stat) return STG_E_INVALIDPOINTER;
        ZeroMemory(stat, sizeof *stat);
        if (!(flags & STATFLAG_NONAME)) {
            size_t bytes = (name_.size() + 1) * sizeof(wchar_t);
            stat->pwcsName = static_cast<LPOLESTR>(CoTaskMemAlloc(bytes));
            if (!stat->pwcsName) return E_OUTOFMEMORY;
            memcpy(stat->pwcsName, name_.c_str(), bytes);
        }
        stat->type = STGTY_STREAM;
        stat->cbSize.QuadPart = size_ < 0 ? 0 : static_cast<ULONGLONG>(size_);
        stat->mtime = stat->ctime = stat->atime = modified_;
        stat->grfMode = STGM_READ;
        return S_OK;
    }

    IFACEMETHODIMP Clone(IStream** result) override {
        if (!result) return STG_E_INVALIDPOINTER;
        *result = nullptr;
        auto* copy = new (std::nothrow) UnpackStream(exe_, file_, name_, size_, modified_);
        if (!copy) return E_OUTOFMEMORY;
        copy->position_ = position_;
        *result = copy;
        return S_OK;
    }

private:
    // Makes the child's output stand at `target`: skips forward, or starts the child again for a position behind.
    HRESULT MoveTo(int64_t target) {
        if (!process_ || target < produced_) {
            Stop();
            HRESULT hr = Start();
            if (FAILED(hr)) return hr;
        }
        BYTE scratch[64 * 1024];
        while (produced_ < target) {
            ULONG want = static_cast<ULONG>(std::min<int64_t>(sizeof scratch, target - produced_)), got = 0;
            HRESULT hr = ReadPipe(scratch, want, &got);
            if (FAILED(hr)) return hr;
            if (got == 0) break; // the end before the position: reads there give nothing
        }
        return S_OK;
    }

    HRESULT Start() {
        SECURITY_ATTRIBUTES inherit{sizeof inherit, nullptr, TRUE};
        HANDLE read_end = nullptr, write_end = nullptr;
        if (!CreatePipe(&read_end, &write_end, &inherit, 1 << 20)) return HRESULT_FROM_WIN32(GetLastError());
        SetHandleInformation(read_end, HANDLE_FLAG_INHERIT, 0);

        HANDLE nul = CreateFileW(L"NUL", GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE, &inherit, OPEN_EXISTING, 0, nullptr);

        std::wstring command = L"\"" + exe_ + L"\" unpack \"" + file_ + L"\"";
        STARTUPINFOEXW startup{};
        startup.StartupInfo.cb = sizeof startup;
        startup.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
        startup.StartupInfo.hStdInput = nul;
        startup.StartupInfo.hStdOutput = write_end;
        startup.StartupInfo.hStdError = nul;

        // Only the pipe and NUL are inherited, not every inheritable handle Explorer happens to have.
        HANDLE handles[2] = {write_end, nul};
        SIZE_T attribute_size = 0;
        InitializeProcThreadAttributeList(nullptr, 1, 0, &attribute_size);
        std::string attributes(attribute_size, '\0');
        auto* list = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(&attributes[0]);
        bool listed = InitializeProcThreadAttributeList(list, 1, 0, &attribute_size) &&
                      UpdateProcThreadAttribute(list, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, handles,
                                                nul != INVALID_HANDLE_VALUE ? sizeof handles : sizeof(HANDLE), nullptr, nullptr);
        startup.lpAttributeList = listed ? list : nullptr;

        PROCESS_INFORMATION child{};
        BOOL started = CreateProcessW(exe_.c_str(), &command[0], nullptr, nullptr, TRUE,
                                      CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT | (listed ? EXTENDED_STARTUPINFO_PRESENT : 0), nullptr,
                                      nullptr, &startup.StartupInfo, &child);
        DWORD start_error = GetLastError();
        if (listed) DeleteProcThreadAttributeList(list);
        CloseHandle(write_end);
        if (nul != INVALID_HANDLE_VALUE) CloseHandle(nul);

        if (!started) {
            CloseHandle(read_end);
            return HRESULT_FROM_WIN32(start_error);
        }

        // The child dies with this stream (and with Explorer).
        job_ = CreateJobObjectW(nullptr, nullptr);
        if (job_) {
            JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
            limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
            SetInformationJobObject(job_, JobObjectExtendedLimitInformation, &limits, sizeof limits);
            AssignProcessToJobObject(job_, child.hProcess);
        }

        CloseHandle(child.hThread);
        process_ = child.hProcess;
        pipe_ = read_end;
        produced_ = 0;
        at_end_ = false;
        end_status_ = S_OK;
        return S_OK;
    }

    HRESULT ReadPipe(BYTE* buffer, ULONG count, ULONG* got) {
        *got = 0;
        if (at_end_) return end_status_; // a failed child fails every later read too, never a silent end
        DWORD n = 0;
        if (!ReadFile(pipe_, buffer, count, &n, nullptr)) {
            DWORD error = GetLastError();
            if (error != ERROR_BROKEN_PIPE) return HRESULT_FROM_WIN32(error);
            n = 0;
        }
        if (n == 0) {
            // The end: the child must have succeeded and written exactly the CSV's length.
            at_end_ = true;
            // Its output is closed, so it is exiting; one that does not is killed now, not when the stream goes.
            if (WaitForSingleObject(process_, 30000) != WAIT_OBJECT_0) {
                TerminateProcess(process_, 1);
                WaitForSingleObject(process_, 5000);
            }
            DWORD code = 1;
            if (!GetExitCodeProcess(process_, &code) || code != 0 || (size_ >= 0 && produced_ != size_))
                end_status_ = STG_E_READFAULT;
            return end_status_;
        }
        produced_ += n;
        *got = n;
        return S_OK;
    }

    void Stop() {
        if (pipe_) CloseHandle(pipe_), pipe_ = nullptr;
        if (process_) {
            TerminateProcess(process_, 1);
            CloseHandle(process_);
            process_ = nullptr;
        }
        if (job_) CloseHandle(job_), job_ = nullptr;
        produced_ = 0;
        at_end_ = false;
        end_status_ = S_OK;
    }

    LONG refs_ = 1;
    std::wstring exe_, file_, name_;
    int64_t size_;
    FILETIME modified_;
    int64_t position_ = 0; // where the caller is
    int64_t produced_ = 0; // how much the child has given
    bool at_end_ = false;
    HRESULT end_status_ = S_OK;
    HANDLE process_ = nullptr, pipe_ = nullptr, job_ = nullptr;
};

} // namespace

HRESULT CreateUnpackStream(const std::wstring& colpack_exe, const std::wstring& file, const std::wstring& name, int64_t size,
                           const FILETIME& modified, REFIID riid, void** result) noexcept {
    if (!result) return E_POINTER;
    *result = nullptr;
    if (GetFileAttributesW(colpack_exe.c_str()) == INVALID_FILE_ATTRIBUTES) return HRESULT_FROM_WIN32(ERROR_FILE_NOT_FOUND);
    try {
        auto* stream = new UnpackStream(colpack_exe, file, name, size, modified);
        HRESULT hr = stream->QueryInterface(riid, result);
        stream->Release();
        return hr;
    } catch (...) {
        return E_OUTOFMEMORY;
    }
}

} // namespace colpack
