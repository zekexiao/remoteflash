#include "remoteflash/win_file_clipboard.h"

#ifdef _WIN32

#include <windows.h>
#include <objidl.h>
#include <shellapi.h>
#include <shlobj.h>
#include <wrl/client.h>

#include <algorithm>
#include <atomic>
#include <condition_variable>
#include <cstdio>
#include <cstring>
#include <cwchar>
#include <deque>
#include <mutex>
#include <string_view>
#include <thread>

#include "remoteflash/log.h"

namespace remoteflash {
namespace {

using Microsoft::WRL::ComPtr;

std::string wideToUtf8(const std::wstring& wide) {
    if (wide.empty())
        return {};
    const int need = WideCharToMultiByte(CP_UTF8, 0, wide.data(), static_cast<int>(wide.size()), nullptr, 0, nullptr,
                                         nullptr);
    if (need <= 0)
        return {};
    std::string out(static_cast<size_t>(need), '\0');
    WideCharToMultiByte(CP_UTF8, 0, wide.data(), static_cast<int>(wide.size()), out.data(), need, nullptr, nullptr);
    return out;
}

std::wstring utf8ToWide(const std::string& utf8) {
    if (utf8.empty())
        return {};
    const int need = MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), nullptr, 0);
    if (need <= 0)
        return {};
    std::wstring out(static_cast<size_t>(need), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, utf8.data(), static_cast<int>(utf8.size()), out.data(), need);
    return out;
}

std::wstring relativeWide(const std::string& name) {
    std::wstring wide = utf8ToWide(name);
    for (wchar_t& ch : wide)
        if (ch == L'/')
            ch = L'\\';
    return wide;
}

bool relativeNameFits(const std::string& name) {
    // Nested protocol paths (validClipFileName) use '/' separators; the wide
    // FILEDESCRIPTORW form uses '\'. Validate the wire name first, then the
    // converted name length and separators.
    if (!validClipFileName(name))
        return false;
    const std::wstring wide = relativeWide(name);
    if (wide.empty())
        return false;
    // FILEDESCRIPTORW::cFileName is MAX_PATH WCHARs including NUL.
    if (wide.size() >= MAX_PATH)
        return false;
    for (wchar_t ch : wide)
        if (ch == L'/' || ch == L'\0')
            return false;
    return true;
}

bool appendFileDropEntries(const std::wstring& fullPath, const std::wstring& relative, unsigned depth,
                           WinClipboardFileSnapshot& out, std::string& error) {
    if (out.descriptors.size() >= kClipFilesMaxEntries || depth > 16) {
        error = "too many clipboard files";
        return false;
    }
    const DWORD attrs = GetFileAttributesW(fullPath.c_str());
    if (attrs == INVALID_FILE_ATTRIBUTES) {
        error = "cannot read clipboard file attributes";
        return false;
    }
    if (attrs & FILE_ATTRIBUTE_REPARSE_POINT) {
        // Never follow junctions/symlinks: a folder copy must not escape the
        // user's selection or loop back into an ancestor.
        return true;
    }
    std::string relativeUtf8 = wideToUtf8(relative);
    std::replace(relativeUtf8.begin(), relativeUtf8.end(), '\\', '/');
    if (!validClipFileName(relativeUtf8)) {
        error = "invalid clipboard file name";
        return false;
    }
    if (!relativeNameFits(relativeUtf8)) {
        error = "clipboard file name is too long";
        return false;
    }
    if (attrs & FILE_ATTRIBUTE_DIRECTORY) {
        ClipFileDesc desc;
        desc.flags = kClipFileFlagDirectory;
        desc.size = 0;
        desc.name = relativeUtf8;
        out.descriptors.push_back(std::move(desc));
        out.paths.emplace_back();
        const std::wstring pattern = fullPath + L"\\*";
        WIN32_FIND_DATAW data{};
        HANDLE find = FindFirstFileW(pattern.c_str(), &data);
        if (find == INVALID_HANDLE_VALUE)
            return true;  // empty or unreadable folder still copies as an empty folder
        bool ok = true;
        do {
            if (wcscmp(data.cFileName, L".") == 0 || wcscmp(data.cFileName, L"..") == 0)
                continue;
            const std::wstring childRel = relative + L"\\" + data.cFileName;
            const std::wstring child = fullPath + L"\\" + data.cFileName;
            if (!appendFileDropEntries(child, childRel, depth + 1, out, error)) {
                ok = false;
                break;
            }
        } while (FindNextFileW(find, &data));
        FindClose(find);
        return ok;
    }
    uint64_t size = 0;
    WIN32_FILE_ATTRIBUTE_DATA info{};
    if (GetFileAttributesExW(fullPath.c_str(), GetFileExInfoStandard, &info))
        size = (static_cast<uint64_t>(info.nFileSizeHigh) << 32) | info.nFileSizeLow;
    ClipFileDesc desc;
    desc.flags = 0;
    desc.size = size;
    desc.name = relativeUtf8;
    out.descriptors.push_back(std::move(desc));
    out.paths.push_back(wideToUtf8(fullPath));
    return true;
}

// ---------------------------------------------------------------------------
// IStream over a local file (random access, no full memory buffering)
// ---------------------------------------------------------------------------
class FileStream final : public IStream {
public:
    explicit FileStream(HANDLE file, uint64_t size) : file_(file), size_(size) {}
    ~FileStream() {
        if (file_ != INVALID_HANDLE_VALUE)
            CloseHandle(file_);
    }

    HRESULT QueryInterface(const IID& iid, void** out) override {
        if (!out)
            return E_POINTER;
        if (iid == IID_IUnknown || iid == IID_ISequentialStream) {
            *out = static_cast<ISequentialStream*>(this);
            AddRef();
            return S_OK;
        }
        if (iid == IID_IStream) {
            *out = static_cast<IStream*>(this);
            AddRef();
            return S_OK;
        }
        *out = nullptr;
        return E_NOINTERFACE;
    }
    ULONG AddRef() override { return ++refs_; }
    ULONG Release() override {
        const ULONG refs = --refs_;
        if (refs == 0)
            delete this;
        return refs;
    }

    HRESULT Read(void* buffer, ULONG count, ULONG* read) override {
        std::lock_guard lock(mutex_);
        if (read)
            *read = 0;
        if (!buffer && count != 0)
            return STG_E_INVALIDPOINTER;
        if (count == 0)
            return S_OK;
        if (pos_ >= size_)
            return S_FALSE;
        const ULONG want = static_cast<ULONG>(std::min<uint64_t>(count, size_ - pos_));
        LARGE_INTEGER offset{};
        offset.QuadPart = static_cast<LONGLONG>(pos_);
        if (!SetFilePointerEx(file_, offset, nullptr, FILE_BEGIN))
            return HRESULT_FROM_WIN32(GetLastError());
        DWORD got = 0;
        if (!ReadFile(file_, buffer, want, &got, nullptr))
            return HRESULT_FROM_WIN32(GetLastError());
        pos_ += got;
        if (read)
            *read = got;
        return got < count ? S_FALSE : S_OK;
    }
    HRESULT Write(const void*, ULONG, ULONG*) override { return STG_E_ACCESSDENIED; }
    HRESULT Seek(LARGE_INTEGER move, DWORD origin, ULARGE_INTEGER* newPos) override {
        std::lock_guard lock(mutex_);
        uint64_t base = 0;
        switch (origin) {
        case STREAM_SEEK_SET: base = 0; break;
        case STREAM_SEEK_CUR: base = pos_; break;
        case STREAM_SEEK_END: base = size_; break;
        default: return STG_E_INVALIDFUNCTION;
        }
        const int64_t target = static_cast<int64_t>(base) + move.QuadPart;
        if (target < 0 || static_cast<uint64_t>(target) > size_)
            return STG_E_INVALIDFUNCTION;
        pos_ = static_cast<uint64_t>(target);
        if (newPos)
            newPos->QuadPart = pos_;
        return S_OK;
    }
    HRESULT SetSize(ULARGE_INTEGER) override { return STG_E_ACCESSDENIED; }
    HRESULT CopyTo(IStream* dest, ULARGE_INTEGER count, ULARGE_INTEGER* read, ULARGE_INTEGER* written) override {
        if (!dest)
            return STG_E_INVALIDPOINTER;
        uint64_t total = 0;
        std::vector<uint8_t> buffer(64 * 1024);
        while (total < count.QuadPart) {
            ULONG got = 0;
            const ULONG chunk =
                static_cast<ULONG>(std::min<uint64_t>(count.QuadPart - total, buffer.size()));
            const HRESULT hr = Read(buffer.data(), chunk, &got);
            if (FAILED(hr)) {
                if (read)
                    read->QuadPart = total;
                if (written)
                    written->QuadPart = total;
                return hr;
            }
            if (got == 0)
                break;
            ULONG put = 0;
            const HRESULT whr = dest->Write(buffer.data(), got, &put);
            if (FAILED(whr)) {
                if (read)
                    read->QuadPart = total;
                if (written)
                    written->QuadPart = total;
                return whr;
            }
            total += put;
            if (put != got || hr == S_FALSE)
                break;
        }
        if (read)
            read->QuadPart = total;
        if (written)
            written->QuadPart = total;
        return S_OK;
    }
    HRESULT Commit(DWORD) override { return S_OK; }
    HRESULT Revert() override { return STG_E_INVALIDFUNCTION; }
    HRESULT LockRegion(ULARGE_INTEGER, ULARGE_INTEGER, DWORD) override { return STG_E_INVALIDFUNCTION; }
    HRESULT UnlockRegion(ULARGE_INTEGER, ULARGE_INTEGER, DWORD) override { return STG_E_INVALIDFUNCTION; }
    HRESULT Stat(STATSTG* stat, DWORD flags) override {
        if (!stat)
            return STG_E_INVALIDPOINTER;
        *stat = {};
        stat->type = STGTY_STREAM;
        stat->cbSize.QuadPart = size_;
        stat->grfMode = STGM_READ | STGM_SHARE_DENY_WRITE;
        if (!(flags & STATFLAG_NONAME)) {
            const wchar_t name[] = L"FileContents";
            const size_t bytes = sizeof(name);
            stat->pwcsName = static_cast<LPOLESTR>(CoTaskMemAlloc(bytes));
            if (!stat->pwcsName)
                return E_OUTOFMEMORY;
            std::memcpy(stat->pwcsName, name, bytes);
        }
        return S_OK;
    }
    HRESULT Clone(IStream** out) override {
        if (!out)
            return E_POINTER;
        *out = nullptr;
        return E_NOTIMPL;
    }

private:
    std::atomic<ULONG> refs_{1};
    HANDLE file_ = INVALID_HANDLE_VALUE;
    uint64_t size_ = 0;
    uint64_t pos_ = 0;
    std::mutex mutex_;
};

// ---------------------------------------------------------------------------
// Delayed IDataObject (FileGroupDescriptorW + FileContents + FileNameW)
// ---------------------------------------------------------------------------
class FileDataObject final : public IDataObject {
public:
    FileDataObject(std::vector<ClipFileDesc> descriptors, std::shared_ptr<ClipFileContentSource> source)
        : descriptors_(std::move(descriptors)), source_(std::move(source)) {
        groupDescriptor_ = static_cast<CLIPFORMAT>(RegisterClipboardFormatW(L"FileGroupDescriptorW"));
        fileContents_ = static_cast<CLIPFORMAT>(RegisterClipboardFormatW(L"FileContents"));
        fileNameW_ = static_cast<CLIPFORMAT>(RegisterClipboardFormatW(L"FileNameW"));
    }

    HRESULT QueryInterface(const IID& iid, void** out) override {
        if (!out)
            return E_POINTER;
        if (iid == IID_IUnknown || iid == IID_IDataObject) {
            *out = static_cast<IDataObject*>(this);
            AddRef();
            return S_OK;
        }
        *out = nullptr;
        return E_NOINTERFACE;
    }
    ULONG AddRef() override { return ++refs_; }
    ULONG Release() override {
        const ULONG refs = --refs_;
        if (refs == 0)
            delete this;
        return refs;
    }

    HRESULT GetData(FORMATETC* format, STGMEDIUM* medium) override {
        if (!format || !medium)
            return STG_E_INVALIDPOINTER;
        *medium = {};
        const CLIPFORMAT cf = format->cfFormat;
        if (cf == groupDescriptor_) {
            if ((format->tymed & TYMED_HGLOBAL) == 0)
                return DV_E_TYMED;
            HGLOBAL mem = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, sizeof(FILEGROUPDESCRIPTORW) +
                                                                          descriptors_.size() * sizeof(FILEDESCRIPTORW));
            if (!mem)
                return E_OUTOFMEMORY;
            auto* group = static_cast<FILEGROUPDESCRIPTORW*>(GlobalLock(mem));
            if (!group) {
                GlobalFree(mem);
                return E_OUTOFMEMORY;
            }
            group->cItems = static_cast<UINT>(descriptors_.size());
            for (size_t i = 0; i < descriptors_.size(); ++i) {
                const auto& desc = descriptors_[i];
                FILEDESCRIPTORW& fd = group->fgd[i];
                fd = {};
                fd.dwFlags = FD_FILESIZE | FD_ATTRIBUTES;
                fd.dwFileAttributes = desc.isDirectory() ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
                fd.nFileSizeHigh = static_cast<DWORD>(desc.size >> 32);
                fd.nFileSizeLow = static_cast<DWORD>(desc.size & 0xFFFFFFFFu);
                const std::wstring wide = relativeWide(desc.name);
                if (wide.size() >= MAX_PATH) {
                    GlobalUnlock(mem);
                    GlobalFree(mem);
                    return E_INVALIDARG;
                }
                std::memcpy(fd.cFileName, wide.c_str(), (wide.size() + 1) * sizeof(wchar_t));
            }
            GlobalUnlock(mem);
            medium->tymed = TYMED_HGLOBAL;
            medium->hGlobal = mem;
            return S_OK;
        }
        if (cf == fileContents_) {
            if ((format->tymed & TYMED_ISTREAM) == 0)
                return DV_E_TYMED;
            if (format->lindex < 0 || static_cast<size_t>(format->lindex) >= descriptors_.size())
                return DV_E_LINDEX;
            const auto index = static_cast<uint32_t>(format->lindex);
            if (descriptors_[index].isDirectory())
                return STG_E_INVALIDFUNCTION;
            if (!source_ || !source_->authorized())
                return STG_E_ACCESSDENIED;
            std::string path;
            if (!source_->acquire(index, path))
                return STG_E_READFAULT;
            const std::wstring wide = utf8ToWide(path);
            HANDLE file = CreateFileW(wide.c_str(), GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE, nullptr,
                                      OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
            if (file == INVALID_HANDLE_VALUE)
                return STG_E_FILENOTFOUND;
            LARGE_INTEGER size{};
            if (!GetFileSizeEx(file, &size) || size.QuadPart < 0) {
                CloseHandle(file);
                return STG_E_READFAULT;
            }
            auto* stream = new FileStream(file, static_cast<uint64_t>(size.QuadPart));
            medium->tymed = TYMED_ISTREAM;
            medium->pstm = stream;
            return S_OK;
        }
        if (cf == fileNameW_) {
            if ((format->tymed & TYMED_HGLOBAL) == 0)
                return DV_E_TYMED;
            if (format->lindex < 0 || static_cast<size_t>(format->lindex) >= descriptors_.size())
                return DV_E_LINDEX;
            const std::wstring wide = relativeWide(descriptors_[static_cast<size_t>(format->lindex)].name);
            const size_t bytes = (wide.size() + 1) * sizeof(wchar_t);
            HGLOBAL mem = GlobalAlloc(GMEM_MOVEABLE | GMEM_ZEROINIT, bytes);
            if (!mem)
                return E_OUTOFMEMORY;
            if (void* dst = GlobalLock(mem)) {
                std::memcpy(dst, wide.c_str(), bytes);
                GlobalUnlock(mem);
                medium->tymed = TYMED_HGLOBAL;
                medium->hGlobal = mem;
                return S_OK;
            }
            GlobalFree(mem);
            return E_OUTOFMEMORY;
        }
        return DV_E_FORMATETC;
    }

    HRESULT GetDataHere(FORMATETC*, STGMEDIUM*) override { return E_NOTIMPL; }
    HRESULT QueryGetData(FORMATETC* format) override {
        if (!format)
            return E_INVALIDARG;
        if (format->cfFormat == groupDescriptor_)
            return (format->tymed & TYMED_HGLOBAL) ? S_OK : DV_E_TYMED;
        if (format->cfFormat == fileContents_) {
            if ((format->tymed & TYMED_ISTREAM) == 0)
                return DV_E_TYMED;
            if (format->lindex < 0 || static_cast<size_t>(format->lindex) >= descriptors_.size())
                return DV_E_LINDEX;
            return descriptors_[static_cast<size_t>(format->lindex)].isDirectory() ? S_FALSE : S_OK;
        }
        if (format->cfFormat == fileNameW_) {
            if ((format->tymed & TYMED_HGLOBAL) == 0)
                return DV_E_TYMED;
            if (format->lindex < 0 || static_cast<size_t>(format->lindex) >= descriptors_.size())
                return DV_E_LINDEX;
            return S_OK;
        }
        return DV_E_FORMATETC;
    }
    HRESULT GetCanonicalFormatEtc(FORMATETC* in, FORMATETC* out) override {
        if (!out)
            return E_INVALIDARG;
        *out = *in;
        out->ptd = nullptr;
        return DATA_S_SAMEFORMATETC;
    }
    HRESULT SetData(FORMATETC*, STGMEDIUM*, BOOL) override { return E_NOTIMPL; }
    HRESULT EnumFormatEtc(DWORD direction, IEnumFORMATETC** out) override {
        if (!out)
            return E_POINTER;
        *out = nullptr;
        if (direction != DATADIR_GET)
            return E_NOTIMPL;
        std::vector<FORMATETC> formats;
        FORMATETC group{};
        group.cfFormat = groupDescriptor_;
        group.tymed = TYMED_HGLOBAL;
        group.lindex = -1;
        formats.push_back(group);
        FORMATETC contents{};
        contents.cfFormat = fileContents_;
        contents.tymed = TYMED_ISTREAM;
        contents.lindex = -1;
        formats.push_back(contents);
        FORMATETC name{};
        name.cfFormat = fileNameW_;
        name.tymed = TYMED_HGLOBAL;
        name.lindex = -1;
        formats.push_back(name);
        return makeEnum(std::move(formats), out);
    }
    HRESULT DAdvise(FORMATETC*, DWORD, IAdviseSink*, DWORD*) override { return OLE_E_ADVISENOTSUPPORTED; }
    HRESULT DUnadvise(DWORD) override { return OLE_E_ADVISENOTSUPPORTED; }
    HRESULT EnumDAdvise(IEnumSTATDATA** out) override {
        if (out)
            *out = nullptr;
        return OLE_E_ADVISENOTSUPPORTED;
    }

private:
    class FormatEnum final : public IEnumFORMATETC {
    public:
        explicit FormatEnum(std::vector<FORMATETC> formats) : formats_(std::move(formats)) {}
        HRESULT QueryInterface(const IID& iid, void** out) override {
            if (!out)
                return E_POINTER;
            if (iid == IID_IUnknown || iid == IID_IEnumFORMATETC) {
                *out = static_cast<IEnumFORMATETC*>(this);
                AddRef();
                return S_OK;
            }
            *out = nullptr;
            return E_NOINTERFACE;
        }
        ULONG AddRef() override { return ++refs_; }
        ULONG Release() override {
            const ULONG refs = --refs_;
            if (refs == 0)
                delete this;
            return refs;
        }
        HRESULT Next(ULONG count, FORMATETC* out, ULONG* fetched) override {
            ULONG got = 0;
            while (got < count && index_ < formats_.size()) {
                if (out)
                    out[got] = formats_[index_];
                ++index_;
                ++got;
            }
            if (fetched)
                *fetched = got;
            return got == count ? S_OK : S_FALSE;
        }
        HRESULT Skip(ULONG count) override {
            index_ = std::min(formats_.size(), index_ + count);
            return index_ == formats_.size() ? S_FALSE : S_OK;
        }
        HRESULT Reset() override {
            index_ = 0;
            return S_OK;
        }
        HRESULT Clone(IEnumFORMATETC** out) override {
            if (!out)
                return E_POINTER;
            auto* copy = new FormatEnum(formats_);
            copy->index_ = index_;
            *out = copy;
            return S_OK;
        }

    private:
        std::atomic<ULONG> refs_{1};
        std::vector<FORMATETC> formats_;
        size_t index_ = 0;
    };

    static HRESULT makeEnum(std::vector<FORMATETC> formats, IEnumFORMATETC** out) {
        *out = new FormatEnum(std::move(formats));
        return S_OK;
    }

    std::atomic<ULONG> refs_{1};
    std::vector<ClipFileDesc> descriptors_;
    std::shared_ptr<ClipFileContentSource> source_;
    CLIPFORMAT groupDescriptor_ = 0;
    CLIPFORMAT fileContents_ = 0;
    CLIPFORMAT fileNameW_ = 0;
};

struct ClipboardCommand {
    enum Type { Publish, ClearIfOwned, Release, Quit } type = Quit;
    std::vector<ClipFileDesc> descriptors;
    std::shared_ptr<ClipFileContentSource> source;
    bool done = false;
    bool ok = true;
    std::string error;
};

std::mutex ownedMutex;
ComPtr<IDataObject> ownedObject;

// Dedicated STA clipboard thread so OLE GetData callbacks (which may block
// while the session transfers a pasted file) never stall the UI or network
// threads and never deadlock on the caller's message pump.
class ClipboardThread {
public:
    ClipboardThread() {
        worker_ = std::thread([this] { run(); });
        std::unique_lock lk(mutex_);
        doneCv_.wait(lk, [&] { return initDone_; });
    }
    ~ClipboardThread() { stop(); }

    bool publish(const std::vector<ClipFileDesc>& descriptors, std::shared_ptr<ClipFileContentSource> source,
                 std::string& error) {
        ClipboardCommand cmd;
        cmd.type = ClipboardCommand::Publish;
        cmd.descriptors = descriptors;
        cmd.source = std::move(source);
        return submit(cmd, error);
    }
    void clearIfOwned() {
        ClipboardCommand cmd;
        cmd.type = ClipboardCommand::ClearIfOwned;
        std::string error;
        submit(cmd, error);
    }
    void releaseOwned() {
        ClipboardCommand cmd;
        cmd.type = ClipboardCommand::Release;
        std::string error;
        submit(cmd, error);
    }

private:
    bool submit(ClipboardCommand& cmd, std::string& error) {
        std::unique_lock lk(doneMutex_);
        if (!started_)
            return false;
        {
            std::lock_guard lk2(mutex_);
            commands_.push_back(&cmd);
        }
        cv_.notify_all();
        doneCv_.wait(lk, [&] { return cmd.done; });
        error = cmd.error;
        return cmd.ok;
    }

    void settle(ClipboardCommand& cmd) {
        {
            std::lock_guard lk(doneMutex_);
            cmd.done = true;
        }
        doneCv_.notify_all();
    }

    void run() {
        const bool ole = winClipboardOleInitialize();
        {
            std::lock_guard lk(doneMutex_);
            started_ = ole;
            initDone_ = true;
        }
        doneCv_.notify_all();
        if (!ole)
            return;
        for (;;) {
            ClipboardCommand* cmd = nullptr;
            {
                std::unique_lock lk(mutex_);
                cv_.wait_for(lk, std::chrono::milliseconds(20),
                             [&] { return !commands_.empty() || quit_; });
                if (!commands_.empty()) {
                    cmd = commands_.front();
                    commands_.pop_front();
                }
            }
            MSG msg;
            while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE))
                DispatchMessageW(&msg);
            if (!cmd) {
                if (quit_)
                    break;
                continue;
            }
            if (cmd->type == ClipboardCommand::Publish) {
                doPublish(*cmd);
            } else if (cmd->type == ClipboardCommand::ClearIfOwned) {
                doClearIfOwned();
            } else if (cmd->type == ClipboardCommand::Release) {
                doReleaseOwned();
            } else if (cmd->type == ClipboardCommand::Quit) {
                doReleaseOwned();
                settle(*cmd);
                break;
            }
            settle(*cmd);
        }
        {
            std::lock_guard lk(mutex_);
            ownedObject.Reset();
        }
        winClipboardOleUninitialize();
    }

    static void doPublish(ClipboardCommand& cmd) {
        auto* raw = new FileDataObject(cmd.descriptors, std::move(cmd.source));
        ComPtr<IDataObject> object;
        object.Attach(raw);
        const HRESULT hr = OleSetClipboard(object.Get());
        if (FAILED(hr)) {
            cmd.ok = false;
            cmd.error = "cannot publish clipboard files";
            return;
        }
        {
            std::lock_guard lk(ownedMutex);
            ownedObject = object;
        }
        cmd.ok = true;
    }

    static void doClearIfOwned() {
        ComPtr<IDataObject> object;
        {
            std::lock_guard lk(ownedMutex);
            object = ownedObject;
        }
        if (!object)
            return;
        if (OleIsCurrentClipboard(object.Get()) == S_OK) {
            OleSetClipboard(nullptr);
            if (OpenClipboard(nullptr)) {
                EmptyClipboard();
                CloseClipboard();
            }
        }
        {
            std::lock_guard lk(ownedMutex);
            if (ownedObject == object)
                ownedObject.Reset();
        }
    }

    static void doReleaseOwned() {
        ComPtr<IDataObject> object;
        {
            std::lock_guard lk(ownedMutex);
            object = ownedObject;
            ownedObject.Reset();
        }
        if (object && OleIsCurrentClipboard(object.Get()) == S_OK)
            OleSetClipboard(nullptr);
    }

    void stop() {
        if (!worker_.joinable())
            return;
        {
            std::lock_guard lk(mutex_);
            quit_ = true;
        }
        cv_.notify_all();
        worker_.join();
    }

    std::mutex mutex_, doneMutex_;
    std::condition_variable cv_, doneCv_;
    std::deque<ClipboardCommand*> commands_;
    bool started_ = false;
    bool initDone_ = false;
    bool quit_ = false;
    std::thread worker_;
};

ClipboardThread& clipboardThreadInstance() {
    static ClipboardThread instance;
    return instance;
}

}  // namespace

bool winClipboardOleInitialize() {
    const HRESULT hr = OleInitialize(nullptr);
    return hr == S_OK || hr == S_FALSE;
}

void winClipboardOleUninitialize() { OleUninitialize(); }

IDataObject* winClipboardCreateFileDataObject(const std::vector<ClipFileDesc>& descriptors,
                                              std::shared_ptr<ClipFileContentSource> source) {
    return new FileDataObject(descriptors, std::move(source));
}

bool winClipboardParseFileDrop(void* hDrop, WinClipboardFileSnapshot& out, std::string& error) {
    out = {};
    error.clear();
    if (!hDrop) {
        error = "no file drop";
        return false;
    }
    const UINT count = DragQueryFileW(static_cast<HDROP>(hDrop), 0xFFFFFFFFu, nullptr, 0);
    if (count == 0) {
        error = "empty file drop";
        return false;
    }
    for (UINT i = 0; i < count; ++i) {
        const UINT len = DragQueryFileW(static_cast<HDROP>(hDrop), i, nullptr, 0);
        if (len == 0 || len > 32767) {
            error = "invalid dropped path";
            return false;
        }
        std::wstring path(len + 1, L'\0');
        const UINT got = DragQueryFileW(static_cast<HDROP>(hDrop), i, path.data(), len + 1);
        if (got == 0) {
            error = "cannot read dropped path";
            return false;
        }
        path.resize(wcslen(path.c_str()));
        const size_t slash = path.find_last_of(L"\\/");
        const std::wstring base = slash == std::wstring::npos ? path : path.substr(slash + 1);
        if (base.empty() || base == L"." || base == L"..") {
            error = "invalid dropped name";
            return false;
        }
        if (!appendFileDropEntries(path, base, 0, out, error))
            return false;
        if (out.descriptors.empty()) {
            error = "only links or unreadable entries were dropped";
            return false;
        }
    }
    return !out.descriptors.empty();
}

bool winClipboardReadLocalFiles(WinClipboardFileSnapshot& out, std::string& error) {
    out = {};
    error.clear();
    if (!OpenClipboard(nullptr))
        return false;
    HANDLE drop = GetClipboardData(CF_HDROP);
    if (!drop) {
        CloseClipboard();
        return false;
    }
    out.sequence = GetClipboardSequenceNumber();
    const bool ok = winClipboardParseFileDrop(drop, out, error);
    CloseClipboard();
    return ok;
}

bool winClipboardPublishFiles(const std::vector<ClipFileDesc>& descriptors,
                              std::shared_ptr<ClipFileContentSource> source, std::string& error) {
    error.clear();
    if (descriptors.empty() || descriptors.size() > kClipFilesMaxEntries) {
        error = "invalid clipboard file list";
        return false;
    }
    std::vector<uint8_t> encoded(kClipTextMaxBytes);
    if (!buildClipFileList(encoded, descriptors)) {
        error = "invalid clipboard file list";
        return false;
    }
    for (const auto& desc : descriptors) {
        if (!relativeNameFits(desc.name)) {
            error = "clipboard file name is too long";
            return false;
        }
    }
    return clipboardThreadInstance().publish(descriptors, std::move(source), error);
}

void winClipboardClearFilesIfOwned() { clipboardThreadInstance().clearIfOwned(); }

void winClipboardReleaseOwnedFiles() { clipboardThreadInstance().releaseOwned(); }

std::string winClipboardEncodeHtml(std::string_view html) {
    if (html.empty())
        return {};
    constexpr const char* startMarker = "<!--StartFragment-->";
    constexpr const char* endMarker = "<!--EndFragment-->";
    const std::string prefix = std::string("<html><body>") + startMarker;
    const std::string suffix = std::string(endMarker) + "</body></html>";
    // Fixed-width decimal fields keep the header length stable while the
    // numbers are filled in.
    char header[256];
    // Build once with zeroes to learn the exact header length, then fill it.
    auto formatHeader = [&](uint64_t startHtml, uint64_t endHtml, uint64_t startFrag, uint64_t endFrag) {
        std::snprintf(header, sizeof(header),
                      "Version:0.9\r\nStartHTML:%010llu\r\nEndHTML:%010llu\r\nStartFragment:%010llu\r\n"
                      "EndFragment:%010llu\r\n",
                      static_cast<unsigned long long>(startHtml), static_cast<unsigned long long>(endHtml),
                      static_cast<unsigned long long>(startFrag), static_cast<unsigned long long>(endFrag));
        return std::string(header);
    };
    std::string probe = formatHeader(0, 0, 0, 0);
    const size_t headerLen = probe.size();
    const uint64_t startHtml = headerLen;
    const uint64_t startFrag = headerLen + prefix.size();
    const uint64_t endFrag = startFrag + html.size();
    const uint64_t endHtml = headerLen + prefix.size() + html.size() + suffix.size();
    std::string out = formatHeader(startHtml, endHtml, startFrag, endFrag);
    out += prefix;
    out.append(html);
    out += suffix;
    return out;
}

bool winClipboardDecodeHtml(std::string_view raw, std::string& html) {
    html.clear();
    if (raw.empty())
        return false;
    const std::string_view startMarker = "<!--StartFragment-->";
    const std::string_view endMarker = "<!--EndFragment-->";
    const size_t start = raw.find(startMarker);
    if (start != std::string_view::npos) {
        const size_t bodyStart = start + startMarker.size();
        const size_t end = raw.find(endMarker, bodyStart);
        if (end != std::string_view::npos && end >= bodyStart) {
            html.assign(raw.substr(bodyStart, end - bodyStart));
            return !html.empty();
        }
    }
    // Fall back to the explicit offset header when the markers are missing.
    auto offset = [&](std::string_view key) -> size_t {
        const size_t pos = raw.find(key);
        if (pos == std::string_view::npos)
            return std::string_view::npos;
        size_t i = pos + key.size();
        while (i < raw.size() && (raw[i] == ' ' || raw[i] == '\t'))
            ++i;
        uint64_t value = 0;
        bool any = false;
        while (i < raw.size() && raw[i] >= '0' && raw[i] <= '9') {
            any = true;
            value = value * 10 + static_cast<uint64_t>(raw[i] - '0');
            if (value > raw.size())
                return std::string_view::npos;
            ++i;
        }
        return any ? static_cast<size_t>(value) : std::string_view::npos;
    };
    const size_t fragStart = offset("StartFragment:");
    const size_t fragEnd = offset("EndFragment:");
    if (fragStart != std::string_view::npos && fragEnd != std::string_view::npos && fragEnd > fragStart &&
        fragEnd <= raw.size()) {
        html.assign(raw.substr(fragStart, fragEnd - fragStart));
        return !html.empty();
    }
    return false;
}

static bool putClipboardBytes(UINT format, const void* data, size_t size) {
    HGLOBAL mem = GlobalAlloc(GMEM_MOVEABLE, size);
    if (!mem)
        return false;
    if (void* dst = GlobalLock(mem)) {
        if (size)
            std::memcpy(dst, data, size);
        GlobalUnlock(mem);
        if (SetClipboardData(format, mem))
            return true;
    }
    GlobalFree(mem);
    return false;
}

bool winClipboardWriteHtml(std::string_view plain, std::string_view html, std::string& error) {
    error.clear();
    const std::string encoded = winClipboardEncodeHtml(html);
    if (encoded.empty()) {
        error = "empty HTML";
        return false;
    }
    const UINT htmlFormat = RegisterClipboardFormatW(L"HTML Format");
    bool opened = false;
    for (int attempt = 0; attempt < 8 && !opened; ++attempt) {
        opened = OpenClipboard(nullptr) != FALSE;
        if (!opened)
            Sleep(20);
    }
    if (!opened) {
        error = "cannot open clipboard";
        return false;
    }
    bool ok = false;
    if (EmptyClipboard()) {
        if (!plain.empty()) {
            const std::wstring wide = utf8ToWide(std::string(plain));
            ok = putClipboardBytes(CF_UNICODETEXT, wide.c_str(), (wide.size() + 1) * sizeof(wchar_t));
        }
        if (htmlFormat && putClipboardBytes(htmlFormat, encoded.data(), encoded.size()))
            ok = true;
        else
            ok = false;
    }
    CloseClipboard();
    if (!ok)
        error = "cannot write HTML clipboard";
    return ok;
}

bool winClipboardReadLocalHtml(std::string& plain, std::string& html) {
    plain.clear();
    html.clear();
    const UINT htmlFormat = RegisterClipboardFormatW(L"HTML Format");
    if (!htmlFormat)
        return false;
    bool opened = false;
    for (int attempt = 0; attempt < 4 && !opened; ++attempt) {
        opened = OpenClipboard(nullptr) != FALSE;
        if (!opened)
            Sleep(20);
    }
    if (!opened)
        return false;
    bool ok = false;
    if (IsClipboardFormatAvailable(htmlFormat)) {
        if (HANDLE mem = GetClipboardData(htmlFormat)) {
            const SIZE_T size = GlobalSize(mem);
            if (size > 0 && size < 4 * 1024 * 1024) {
                const auto* data = static_cast<const char*>(GlobalLock(mem));
                if (data) {
                    ok = winClipboardDecodeHtml({data, size}, html);
                    GlobalUnlock(mem);
                }
            }
        }
    }
    if (HANDLE mem = GetClipboardData(CF_UNICODETEXT)) {
        const SIZE_T size = GlobalSize(mem);
        if (size >= sizeof(wchar_t) && size <= (kClipTextMaxBytes + 2) * sizeof(wchar_t)) {
            const auto* data = static_cast<const wchar_t*>(GlobalLock(mem));
            if (data) {
                std::wstring wide(data, size / sizeof(wchar_t));
                while (!wide.empty() && wide.back() == L'\0')
                    wide.pop_back();
                plain = wideToUtf8(wide);
                GlobalUnlock(mem);
            }
        }
    }
    CloseClipboard();
    return ok;
}

#endif  // _WIN32

}  // namespace remoteflash
