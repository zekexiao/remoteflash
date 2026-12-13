#include "virtual_display.h"

#include <algorithm>
#include <cwchar>
#include <cwctype>
#include <iterator>
#include <limits>
#include <optional>
#include <string>
#include <vector>

#include "file_access.h"

#include <dxgi.h>
#include <shlwapi.h>
#include <wrl/client.h>
#include <xmllite.h>

namespace {
using Microsoft::WRL::ComPtr;
using Status = remoteflash::VirtualDisplayStatus;

struct Handle {
    HANDLE value;
    explicit Handle(HANDLE h) : value(h) {}
    Handle(const Handle&) = delete;
    Handle& operator=(const Handle&) = delete;
    ~Handle() {
        if (value && value != INVALID_HANDLE_VALUE)
            CloseHandle(value);
    }
};

struct Output {
    std::wstring name, id;
    bool active;

    bool isVirtual() const {
        constexpr wchar_t prefix[] = LR"(\\?\DISPLAY#MTT1337#)";
        return active && !_wcsnicmp(id.c_str(), prefix, std::size(prefix) - 1);
    }
    bool operator==(const Output& other) const {
        return active == other.active && !_wcsicmp(name.c_str(), other.name.c_str()) &&
               !_wcsicmp(id.c_str(), other.id.c_str());
    }
};
using Outputs = std::vector<Output>;

// Match DxgiFrameSource, including indices occupied by detached outputs. A mirror or
// duplicate identifier makes the difference between two snapshots ambiguous.
std::optional<Outputs> snapshot() {
    ComPtr<IDXGIFactory1> factory;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))))
        return {};
    Outputs result;
    for (UINT a = 0;; ++a) {
        ComPtr<IDXGIAdapter1> adapter;
        HRESULT hr = factory->EnumAdapters1(a, &adapter);
        if (hr == DXGI_ERROR_NOT_FOUND)
            return result;
        if (FAILED(hr))
            return {};
        for (UINT i = 0;; ++i) {
            ComPtr<IDXGIOutput> output;
            hr = adapter->EnumOutputs(i, &output);
            if (hr == DXGI_ERROR_NOT_FOUND)
                break;
            DXGI_OUTPUT_DESC desc{};
            DISPLAY_DEVICEW device{sizeof(device)}, second{sizeof(second)};
            if (FAILED(hr) || FAILED(output->GetDesc(&desc)) || !desc.DeviceName[0] ||
                !EnumDisplayDevicesW(desc.DeviceName, 0, &device, EDD_GET_DEVICE_INTERFACE_NAME) ||
                !device.DeviceID[0] || EnumDisplayDevicesW(desc.DeviceName, 1, &second, EDD_GET_DEVICE_INTERFACE_NAME))
                return {};
            for (const auto& old : result)
                if (!_wcsicmp(old.name.c_str(), desc.DeviceName) || !_wcsicmp(old.id.c_str(), device.DeviceID))
                    return {};
            result.push_back({desc.DeviceName, device.DeviceID, desc.AttachedToDesktop && (device.StateFlags & 3) == 3});
        }
    }
}

template <typename Accept>
std::optional<Outputs> stable(Accept accept) {
    auto previous = snapshot();
    for (int i = 0; i < 12; ++i) {
        Sleep(250);
        auto current = snapshot();
        if (current && current == previous && accept(*current))
            return current;
        previous = std::move(current);
    }
    return {};
}

int addedIndex(const Outputs& before, const Outputs& now) {
    if (now.size() != before.size() + 1)
        return -1;
    for (const auto& old : before)
        if (std::find(now.begin(), now.end(), old) == now.end())
            return -1;
    for (size_t i = 0; i < now.size(); ++i)
        if (now[i].isVirtual() && std::find(before.begin(), before.end(), now[i]) == before.end())
            return static_cast<int>(i);
    return -1;
}

struct Settings {
    std::wstring path;
    std::vector<BYTE> bytes;
    ULONGLONG modified = 0;
    int count = 0;
    std::vector<std::pair<XmlNodeType, std::wstring>> content;

    bool matches(const Settings& other) const {
        return path == other.path && modified == other.modified && bytes == other.bytes;
    }
    bool sameConfig(const Settings& other) const { return path == other.path && content == other.content; }
};

// Keep an ordered representation excluding only the count and formatting whitespace.
// The driver's XmlLite writer cannot preserve attributes, namespaces or empty elements.
Status parse(Settings& settings) {
    ComPtr<IStream> stream;
    stream.Attach(SHCreateMemStream(settings.bytes.data(), static_cast<UINT>(settings.bytes.size())));
    ComPtr<IXmlReader> reader;
    if (!stream || FAILED(CreateXmlReader(IID_PPV_ARGS(&reader), nullptr)) ||
        FAILED(reader->SetProperty(XmlReaderProperty_DtdProcessing, DtdProcessing_Prohibit)) ||
        FAILED(reader->SetInput(stream.Get())))
        return Status::Failed;
    std::vector<std::wstring> stack;
    XmlNodeType type{};
    HRESULT hr;
    bool inCount = false;
    while ((hr = reader->Read(&type)) == S_OK) {
        const wchar_t* value = nullptr;
        if (type == XmlNodeType_Whitespace || type == XmlNodeType_XmlDeclaration)
            continue;
        if (type == XmlNodeType_Element) {
            UINT attributes = 0;
            if (inCount || reader->IsEmptyElement() || FAILED(reader->GetAttributeCount(&attributes)) || attributes ||
                FAILED(reader->GetQualifiedName(&value, nullptr)))
                return Status::Conflict;
            if (stack.empty() && wcscmp(value, L"vdd_settings"))
                return Status::Conflict;
            if (!wcscmp(value, L"count")) {
                if (settings.count || stack.size() != 2 || stack.back() != L"monitors")
                    return Status::Conflict;
                inCount = true;
            }
            stack.emplace_back(value);
        } else if (type == XmlNodeType_EndElement) {
            if (stack.empty() || (settings.content.back().first == XmlNodeType_Element && !inCount) ||
                (inCount && !settings.count))
                return Status::Conflict;
            inCount = false;
            stack.pop_back();
            value = L"";
        } else if (type == XmlNodeType_Text || type == XmlNodeType_Comment) {
            if (FAILED(reader->GetValue(&value, nullptr)))
                return Status::Failed;
            if (stack.empty())
                continue;
            if (inCount) {
                wchar_t* end = nullptr;
                const long number = wcstol(value, &end, 10);
                while (iswspace(*end))
                    ++end;
                if (type != XmlNodeType_Text || settings.count || *end || number < 1 ||
                    number >= std::numeric_limits<int>::max())
                    return Status::Conflict;
                settings.count = static_cast<int>(number);
                continue;
            }
        } else {
            return Status::Conflict;
        }
        settings.content.emplace_back(type, value);
    }
    if (hr != S_FALSE)
        return Status::Failed;
    return settings.count ? Status::Ok : Status::Conflict;
}

ULONGLONG ticks(FILETIME time) {
    return (static_cast<ULONGLONG>(time.dwHighDateTime) << 32) | time.dwLowDateTime;
}

ULONGLONG now() {
    FILETIME time;
    GetSystemTimeAsFileTime(&time);
    return ticks(time);
}

Status readSettings(Settings& out) {
    wchar_t path[1024]{};
    DWORD size = sizeof(path);
    const auto error = RegGetValueW(HKEY_LOCAL_MACHINE, LR"(SOFTWARE\MikeTheTech\VirtualDisplayDriver)", L"VDDPATH",
                                    RRF_SUBKEY_WOW6464KEY | RRF_RT_REG_SZ, nullptr, path, &size);
    if (error != ERROR_SUCCESS && error != ERROR_FILE_NOT_FOUND && error != ERROR_PATH_NOT_FOUND)
        return Status::DriverUnavailable;
    std::filesystem::path dir = error == ERROR_SUCCESS ? path : LR"(C:\VirtualDisplayDriver)";
    if (!dir.is_absolute() || dir.root_name().wstring().size() != 2)
        return Status::DriverUnavailable;
    out = {};
    out.path = (dir / L"vdd_settings.xml").wstring();
    Handle file(CreateFileW(out.path.c_str(), GENERIC_READ, FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                            FILE_FLAG_OPEN_REPARSE_POINT | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr));
    if (file.value == INVALID_HANDLE_VALUE)
        return Status::DriverUnavailable;
    BY_HANDLE_FILE_INFORMATION info{};
    if (GetFileType(file.value) != FILE_TYPE_DISK || !GetFileInformationByHandle(file.value, &info) ||
        (info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) || info.nFileSizeHigh || info.nFileSizeLow > 1024 * 1024)
        return Status::Failed;
    out.modified = ticks(info.ftLastWriteTime);
    out.bytes.resize(info.nFileSizeLow);
    DWORD read = 0;
    if (!ReadFile(file.value, out.bytes.data(), info.nFileSizeLow, &read, nullptr) || read != info.nFileSizeLow)
        return Status::Failed;
    return parse(out);
}

constexpr wchar_t pipeName[] = LR"(\\.\pipe\MTTVirtualDisplayPipe)";

HANDLE connectPipe() {
    const auto deadline = GetTickCount64() + 800;
    do {
        HANDLE pipe = CreateFileW(pipeName, GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING,
                                  FILE_FLAG_OVERLAPPED | SECURITY_SQOS_PRESENT | SECURITY_IDENTIFICATION, nullptr);
        if (pipe != INVALID_HANDLE_VALUE || GetLastError() != ERROR_PIPE_BUSY)
            return pipe;
        if (!WaitNamedPipeW(pipeName, 100) && GetLastError() != ERROR_SEM_TIMEOUT)
            break;
    } while (GetTickCount64() < deadline);
    return INVALID_HANDLE_VALUE;
}

struct PipeIo {
    Handle event{CreateEventW(nullptr, TRUE, FALSE, nullptr)};
    OVERLAPPED operation{};
    wchar_t buffer[2048]{};
};

void CALLBACK releaseIo(PTP_CALLBACK_INSTANCE, void* context, PTP_WAIT wait, TP_WAIT_RESULT) {
    CloseThreadpoolWait(wait);
    delete static_cast<PipeIo*>(context);
}

// Driver logs can fill the pipe. Drain until disconnect, with one deadline for both
// directions. Cancellation is asynchronous, so keep the buffer alive until signalled.
bool sendCount(HANDLE pipe, int count) {
    auto io = std::make_unique<PipeIo>();
    if (!io->event.value)
        return false;
    auto wait = CreateThreadpoolWait(releaseIo, io.get(), nullptr);
    if (!wait)
        return false;
    const int length = swprintf_s(io->buffer, L"SETDISPLAYCOUNT %d", count);
    const DWORD bytes = static_cast<DWORD>((length + 1) * sizeof(wchar_t));
    const auto deadline = GetTickCount64() + 1300;
    bool writing = true;
    while (GetTickCount64() < deadline) {
        io->operation = {};
        io->operation.hEvent = io->event.value;
        ResetEvent(io->event.value);
        DWORD transferred = 0;
        BOOL done = writing ? WriteFile(pipe, io->buffer, bytes, &transferred, &io->operation)
                            : ReadFile(pipe, io->buffer, sizeof(io->buffer), &transferred, &io->operation);
        if (!done && GetLastError() == ERROR_IO_PENDING) {
            const auto start = GetTickCount64();
            const DWORD remaining = start >= deadline ? 0 : static_cast<DWORD>(deadline - start);
            if (WaitForSingleObject(io->event.value, remaining) != WAIT_OBJECT_0) {
                CancelIoEx(pipe, &io->operation);
                auto* pending = io.release();
                SetThreadpoolWait(wait, pending->event.value, nullptr);
                return false;
            }
            done = GetOverlappedResult(pipe, &io->operation, &transferred, FALSE);
        }
        if (!done || !transferred || (writing && transferred != bytes))
            break;
        writing = false;
    }
    CloseThreadpoolWait(wait);
    return GetTickCount64() < deadline;
}
}  // namespace

struct HostVirtualDisplay::State {
    Outputs baseline;
    int originalIndex = -1;
    std::optional<Settings> original, written;
    ULONGLONG started = 0, unconfirmedUntil = 0;

    Status conflict() {
        written.reset();
        unconfirmedUntil = 0;
        return Status::Conflict;
    }

    Status verify() {
        Settings current;
        const auto status = readSettings(current);
        if (status == Status::Conflict)
            return conflict();
        if (status != Status::Ok)
            return Status::Pending;
        if (current.sameConfig(*original) && current.count == original->count) {
            original.reset();
            written.reset();
            unconfirmedUntil = 0;
            return Status::Ok;
        }
        if (written && written->matches(current))
            return Status::Ok;
        // A failed readback may be retried only within the original write interval.
        // Once a conflicting edit is observed we never reclaim the file.
        if (unconfirmedUntil && current.modified >= started && current.modified <= unconfirmedUntil &&
            current.sameConfig(*original) && current.count == original->count + 1) {
            written = std::move(current);
            unconfirmedUntil = 0;
            return Status::Ok;
        }
        return conflict();
    }

    Status change(const Settings& before, int target, bool adding) {
        Handle pipe(connectPipe());
        if (pipe.value == INVALID_HANDLE_VALUE)
            return Status::DriverUnavailable;
        Settings current;
        auto status = readSettings(current);
        if (status == Status::Conflict || (status == Status::Ok && !current.matches(before)))
            return conflict();
        if (status != Status::Ok)
            return adding ? status : Status::Pending;

        if (adding) {
            original = before;
            started = now();
        }
        const bool completed = sendCount(pipe.value, target);
        // No success response. Retry reads only, never repeat a possibly applied command.
        for (int i = 0; i <= 6; ++i) {
            if (i)
                Sleep(100);
            status = readSettings(current);
            if (status == Status::Conflict)
                return conflict();
            if (status == Status::Ok && !current.matches(before))
                break;
        }
        constexpr ULONGLONG twoSeconds = 20'000'000;
        if (status != Status::Ok) {
            if (adding)
                unconfirmedUntil = std::min(now(), started + twoSeconds);
            return Status::Pending;
        }
        if (current.matches(before)) {
            if (adding && completed) {
                original.reset();
                return Status::Failed;
            }
            return Status::Pending;
        }
        if (!before.sameConfig(current) || current.count != target ||
            (adding && (current.modified < started || current.modified > started + twoSeconds)))
            return conflict();
        if (adding) {
            written = std::move(current);
        } else {
            original.reset();
            written.reset();
        }
        return Status::Ok;
    }
};

HostVirtualDisplay::HostVirtualDisplay() : state_(std::make_unique<State>()) {}
HostVirtualDisplay::~HostVirtualDisplay() = default;

bool HostVirtualDisplay::pending() const { return state_->original.has_value(); }

int HostVirtualDisplay::originalOutput() const {
    const auto& s = *state_;
    if (s.originalIndex < 0 || static_cast<size_t>(s.originalIndex) >= s.baseline.size())
        return -1;
    const auto& id = s.baseline[s.originalIndex].id;
    if (id.empty())
        return -1;

    // snapshot() rejects duplicate IDs. Only the original device and its current
    // capture index need to agree across samples, even if DISPLAY names change.
    const auto locate = [&id]() {
        const auto outputs = snapshot();
        if (outputs) {
            for (size_t i = 0; i < outputs->size(); ++i) {
                const auto& output = (*outputs)[i];
                if (output.active && !_wcsicmp(output.id.c_str(), id.c_str()))
                    return static_cast<int>(i);
            }
        }
        return -1;
    };
    const int first = locate();
    if (first < 0)
        return -1;
    Sleep(250);
    return locate() == first ? first : -1;
}

void HostVirtualDisplay::abandon() {
    // Relinquish the configuration without losing the original monitor identity.
    state_->original.reset();
    state_->written.reset();
    state_->unconfirmedUntil = 0;
}

Status HostVirtualDisplay::add(int originalIndex, int& targetIndex) {
    targetIndex = -1;
    UserImpersonation user;
    if (!user.ok())
        return Status::Denied;
    auto& s = *state_;
    if (!pending()) {
        Settings before;
        auto status = readSettings(before);
        if (status != Status::Ok)
            return status;
        auto baseline = stable([](const Outputs&) { return true; });
        if (!baseline || originalIndex < 0 || static_cast<size_t>(originalIndex) >= baseline->size() ||
            !(*baseline)[originalIndex].active)
            return Status::Failed;
        const auto virtualCount = std::count_if(baseline->begin(), baseline->end(),
                                                [](const Output& output) { return output.isVirtual(); });
        if (virtualCount != before.count)
            return Status::Conflict;
        s.baseline = std::move(*baseline);
        s.originalIndex = originalIndex;
        status = s.change(before, before.count + 1, true);
        if (status != Status::Ok)
            return status;
    }

    auto outputs = stable([&](const Outputs& now) { return addedIndex(s.baseline, now) >= 0; });
    const auto status = s.verify();
    if (status != Status::Ok)
        return status;
    if (!pending())
        return Status::Conflict;
    if (!outputs)
        return Status::Pending;
    targetIndex = addedIndex(s.baseline, *outputs);
    return Status::Ok;
}

Status HostVirtualDisplay::restore(int& targetIndex) {
    targetIndex = -1;
    UserImpersonation user;
    if (!user.ok())
        return Status::Denied;
    auto& s = *state_;
    if (pending()) {
        auto status = s.verify();
        if (status != Status::Ok)
            return status;
        if (pending()) {
            status = s.change(*s.written, s.original->count, false);
            if (status != Status::Ok)
                return status;
        }
    }
    if (s.originalIndex < 0)
        return Status::Ok;
    // Driver restarts can reorder adapters. Require the entire baseline to return,
    // then resolve the original monitor by identity in the current capture order.
    auto outputs = stable([&](const Outputs& now) {
        return std::is_permutation(now.begin(), now.end(), s.baseline.begin(), s.baseline.end());
    });
    if (!outputs)
        return Status::Pending;
    auto original = std::find(outputs->begin(), outputs->end(), s.baseline[s.originalIndex]);
    targetIndex = static_cast<int>(original - outputs->begin());
    return Status::Ok;
}
