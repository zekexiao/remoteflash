#include "service.h"

#include <sddl.h>
#include <userenv.h>
#include <wincrypt.h>
#include <wtsapi32.h>

#include <algorithm>
#include <cstdio>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <iterator>
#include <string_view>
#include <utility>

#include "../device_id.h"
#include "remoteflash/clock.h"
#include "remoteflash/crypto.h"
#include "remoteflash/log.h"
#include "remoteflash/relay_protocol.h"
#include "secure_attention.h"
#include "state_dir.h"

namespace remoteflash::service {

namespace {

constexpr int kBackoffs[] = {1, 2, 4, 8, 16, 30};
constexpr size_t kBackoffCount = sizeof(kBackoffs) / sizeof(kBackoffs[0]);
constexpr size_t kLogRingLines = 300;
constexpr size_t kClientQueueLimit = 2000;
constexpr uint64_t kStableRunUs = 60'000'000;

std::wstring widen(const std::string& text) {
    if (text.empty())
        return {};
    const int needed = MultiByteToWideChar(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), nullptr, 0);
    std::wstring out(static_cast<size_t>(needed), L'\0');
    MultiByteToWideChar(CP_UTF8, 0, text.data(), static_cast<int>(text.size()), out.data(), needed);
    return out;
}

bool enablePrivilege(const wchar_t* name) {
    HANDLE token = nullptr;
    if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, &token))
        return false;
    LUID luid{};
    bool ok = false;
    if (LookupPrivilegeValueW(nullptr, name, &luid)) {
        TOKEN_PRIVILEGES tp{};
        tp.PrivilegeCount = 1;
        tp.Privileges[0].Luid = luid;
        tp.Privileges[0].Attributes = SE_PRIVILEGE_ENABLED;
        ok = AdjustTokenPrivileges(token, FALSE, &tp, sizeof(tp), nullptr, nullptr) != FALSE &&
             GetLastError() == ERROR_SUCCESS;
    }
    CloseHandle(token);
    return ok;
}

std::string trimLine(std::string line) {
    while (!line.empty() && (line.back() == '\r' || line.back() == '\n'))
        line.pop_back();
    return line;
}

std::string readSmallFile(const std::string& path) {
    std::ifstream in(path, std::ios::binary);
    if (!in)
        return {};
    return std::string(std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>());
}

// The refresh token is a base64url string (32 random bytes). Keep the pipe
// vocabulary to one whitespace-free token so the command line stays parseable.
bool validRefreshToken(const std::string& token) {
    if (token.empty() || token.size() > 128)
        return false;
    for (char c : token)
        if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
            return false;
    return true;
}

std::string base64Encode(const uint8_t* data, size_t size) {
    DWORD length = 0;
    if (!CryptBinaryToStringA(data, static_cast<DWORD>(size), CRYPT_STRING_BASE64 | CRYPT_STRING_NOCRLF, nullptr,
                              &length))
        return {};
    std::string text(length, '\0');
    if (!CryptBinaryToStringA(data, static_cast<DWORD>(size), CRYPT_STRING_BASE64 | CRYPT_STRING_NOCRLF, text.data(),
                              &length))
        return {};
    text.resize(length);
    while (!text.empty() && (text.back() == '\0' || text.back() == '\r' || text.back() == '\n'))
        text.pop_back();
    return text;
}

bool base64Decode(const std::string& text, std::vector<uint8_t>& out) {
    DWORD length = 0;
    if (!CryptStringToBinaryA(text.c_str(), static_cast<DWORD>(text.size()), CRYPT_STRING_BASE64, nullptr, &length,
                              nullptr, nullptr) ||
        length == 0)
        return false;
    out.resize(length);
    if (!CryptStringToBinaryA(text.c_str(), static_cast<DWORD>(text.size()), CRYPT_STRING_BASE64, out.data(), &length,
                              nullptr, nullptr))
        return false;
    out.resize(length);
    return true;
}

bool writeFileAtomic(const std::string& path, const void* data, size_t size) {
    const std::string temp = path + ".tmp";
    {
        std::ofstream out(temp, std::ios::binary | std::ios::trunc);
        if (!out)
            return false;
        out.write(static_cast<const char*>(data), static_cast<std::streamsize>(size));
        out.close();
        if (!out)
            return false;
    }
    if (!MoveFileExA(temp.c_str(), path.c_str(), MOVEFILE_REPLACE_EXISTING)) {
        DeleteFileA(temp.c_str());
        return false;
    }
    return true;
}

// Named-pipe instances must be opened overlapped: a synchronous handle
// serializes I/O, so the reader's pending ReadFile makes the writer's WriteFile
// fail with ERROR_NO_DATA (232) - full duplex needs FILE_FLAG_OVERLAPPED.
// Each thread owns one completion event and has at most one operation in
// flight, so waiting on the event is unambiguous even with a pending read and
// a write on the same handle.
class PipeOp {
public:
    PipeOp() : event_(CreateEventW(nullptr, TRUE, FALSE, nullptr)) { overlapped_.hEvent = event_; }
    ~PipeOp() {
        if (event_)
            CloseHandle(event_);
    }
    PipeOp(const PipeOp&) = delete;
    PipeOp& operator=(const PipeOp&) = delete;

    // The OVERLAPPED carries system-maintained state; every new operation needs
    // a clean one (with our event kept).
    OVERLAPPED& overlapped() {
        const HANDLE event = overlapped_.hEvent;
        overlapped_ = OVERLAPPED{};
        overlapped_.hEvent = event;
        return overlapped_;
    }

    bool run(HANDLE pipe, BOOL ok, DWORD& bytes) {
        lastError_ = ERROR_SUCCESS;
        if (ok)
            return true;
        lastError_ = GetLastError();
        if (lastError_ != ERROR_IO_PENDING)
            return false;
        if (WaitForSingleObject(event_, INFINITE) != WAIT_OBJECT_0) {
            lastError_ = GetLastError();
            return false;
        }
        if (!GetOverlappedResult(pipe, &overlapped_, &bytes, FALSE)) {
            lastError_ = GetLastError();
            return false;
        }
        return true;
    }

    DWORD error() const { return lastError_; }

private:
    HANDLE event_ = nullptr;
    OVERLAPPED overlapped_{};
    DWORD lastError_ = ERROR_SUCCESS;
};

struct ChildLaunchResources {
    HANDLE outRead = nullptr, outWrite = nullptr, inRead = nullptr, inWrite = nullptr;
    HANDLE processToken = nullptr, primaryToken = nullptr, userToken = nullptr;
    void* environment = nullptr;

    ~ChildLaunchResources() { close(); }

    void close() {
        for (auto* handle : {&outRead, &outWrite, &inRead, &inWrite, &processToken, &primaryToken, &userToken}) {
            if (*handle)
                CloseHandle(std::exchange(*handle, nullptr));
        }
        if (environment)
            DestroyEnvironmentBlock(std::exchange(environment, nullptr));
    }
};

// The event protocol is "@event <name> [value]"; the service keeps the last
// value per name so a control center that connects later still sees the
// current password, device id and state without replaying stale transitions.
bool softwareSasAllowed() {
    DWORD value = 0;
    DWORD size = sizeof(value);
    const LSTATUS status =
        RegGetValueW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies\\System",
                     L"SoftwareSASGeneration", RRF_RT_REG_DWORD, nullptr, &value, &size);
    return status == ERROR_SUCCESS && remoteflash::host::softwareSasPolicyAllowsServices(value);
}

void updateEvent(std::vector<std::pair<std::string, std::string>>& events, const std::string& line) {
    const std::string body = line.substr(std::strlen(remoteflash::log::kEventPrefix));
    const size_t split = body.find(' ');
    const std::string name = split == std::string::npos ? body : body.substr(0, split);
    const std::string value = split == std::string::npos ? std::string() : body.substr(split + 1);
    for (auto& [n, v] : events) {
        if (n == name) {
            v = value;
            return;
        }
    }
    events.emplace_back(name, value);
}

}  // namespace

PipeClient::~PipeClient() {
    {
        std::lock_guard lk(m);
        closing = true;
    }
    cv.notify_all();
    if (pipe) {
        CancelIoEx(pipe, nullptr);
        DisconnectNamedPipe(pipe);
    }
    if (reader.joinable())
        reader.join();
    if (writer.joinable())
        writer.join();
    if (pipe)
        CloseHandle(pipe);
}

ServiceRuntime::ServiceRuntime() = default;

ServiceRuntime::~ServiceRuntime() {
    requestStop();
    if (acceptThread_.joinable())
        acceptThread_.join();
    closeAllClients();
    stopHost(false);
    if (wake_)
        CloseHandle(wake_);
    if (pipeSd_)
        LocalFree(pipeSd_);
}

bool ServiceRuntime::start(std::string& error) {
    if (remoteflash::state::overrideDir().empty())
        remoteflash::state::setDir(kDefaultStateDir);
    stateDir_ = remoteflash::state::dir();
    if (stateDir_.empty()) {
        error = "state directory unavailable";
        return false;
    }
    if (systemMode_)
        remoteflash::state::hardenAcl(stateDir_);

    wake_ = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    if (!wake_) {
        error = "CreateEvent failed";
        return false;
    }

    loadConfig();
    permanent_ = loadPermanent();

    // SYSTEM and Administrators full control, plus Interactive so the normal
    // (non-elevated) control center of the logged-on user can manage sharing -
    // the privileged part (the SYSTEM capture host) stays behind the service.
    // Every connection is additionally checked against the *active console
    // session*, so a background/RDP/FUS session cannot drive this machine.
    // The pipe is local only (PIPE_REJECT_REMOTE_CLIENTS).
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(L"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;IU)",
                                                              SDDL_REVISION_1, &pipeSd_, nullptr)) {
        error = "pipe security descriptor failed";
        return false;
    }

    acceptThread_ = std::thread(&ServiceRuntime::acceptLoop, this);
    remoteflash::log::info("service: state dir %s\n", stateDir_.c_str());
    return true;
}

void ServiceRuntime::requestStop() {
    stop_ = true;
    if (wake_)
        SetEvent(wake_);
    {
        std::lock_guard lk(acceptMutex_);
        if (acceptPipe_) {
            // CancelIoEx aborts a ConnectNamedPipe that is still waiting for a
            // client; DisconnectNamedPipe covers one that already connected.
            CancelIoEx(acceptPipe_, nullptr);
            DisconnectNamedPipe(acceptPipe_);
        }
    }
}

void ServiceRuntime::notify() {
    if (wake_)
        SetEvent(wake_);
}

void ServiceRuntime::run() {
    // The host is started by a control center (start command) and stopped when
    // the last control center disconnects, so its lifetime matches portable
    // mode. Nothing runs until a control center asks for it.
    for (;;) {
        WaitForSingleObject(wake_, 500);
        if (stop_)
            break;
        std::deque<Command> commands;
        {
            std::lock_guard lk(commandsMutex_);
            commands.swap(commands_);
        }
        for (const Command& command : commands)
            handleCommand(command.line, command.elevated);
        reapClients();
        reconcile();
    }

    stopHost(true);
    // The accept thread keeps a raw PipeClient pointer while it starts the
    // client's threads, so it must be gone before the clients are destroyed.
    // requestStop() also unblocks a ConnectNamedPipe that is still pending.
    requestStop();
    if (acceptThread_.joinable())
        acceptThread_.join();
    closeAllClients();
    remoteflash::log::info("service: stopped\n");
}

// ---------------------------------------------------------------------------
// Pipe broker
// ---------------------------------------------------------------------------

void ServiceRuntime::acceptLoop() {
    for (;;) {
        if (stop_)
            return;
        SECURITY_ATTRIBUTES sa{sizeof(sa), pipeSd_, FALSE};
        HANDLE pipe = CreateNamedPipeW(kPipePath, PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED,
                                       PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
                                       PIPE_UNLIMITED_INSTANCES, 1 << 16, 1 << 16, 0, &sa);
        if (!pipe) {
            if (stop_)
                return;
            Sleep(500);
            continue;
        }
        OVERLAPPED connectOv{};
        DWORD error = ERROR_SUCCESS;
        {
            // Publish the instance and issue the connect under the same lock
            // requestStop() takes: either the stop sees the handle and cancels
            // the pending connect, or it happens before we get here and the
            // stop check below bails out without blocking.
            std::lock_guard lk(acceptMutex_);
            acceptPipe_ = pipe;
            if (stop_) {
                acceptPipe_ = nullptr;
                CloseHandle(pipe);
                return;
            }
            const BOOL connected = ConnectNamedPipe(pipe, &connectOv);
            error = connected ? ERROR_SUCCESS : GetLastError();
        }
        if (error == ERROR_IO_PENDING) {
            DWORD ignored = 0;
            error = GetOverlappedResult(pipe, &connectOv, &ignored, TRUE) ? ERROR_SUCCESS : GetLastError();
        }
        {
            std::lock_guard lk(acceptMutex_);
            acceptPipe_ = nullptr;
        }
        if (stop_) {
            CloseHandle(pipe);
            return;
        }
        if (error == ERROR_PIPE_CONNECTED)
            error = ERROR_SUCCESS;
        if (error != ERROR_SUCCESS) {
            CloseHandle(pipe);
            Sleep(100);
            continue;
        }

        auto client = std::make_unique<PipeClient>();
        // Only the user sitting at the active console may drive this service:
        // the host it starts captures that session's screen as SYSTEM.
        ULONG clientPid = 0;
        DWORD clientSession = 0;
        const DWORD consoleSession = WTSGetActiveConsoleSessionId();
        const bool identified = GetNamedPipeClientProcessId(pipe, &clientPid) != FALSE &&
                                ProcessIdToSessionId(clientPid, &clientSession) != FALSE;
        if (!identified || consoleSession == 0xFFFFFFFF || clientSession != consoleSession) {
            remoteflash::log::warn("service: rejecting pipe client (session %lu, console %lu)\n",
                                   identified ? clientSession : 0UL, consoleSession);
            DisconnectNamedPipe(pipe);
            CloseHandle(pipe);
            continue;
        }
        client->session = clientSession;
        // Launching the SYSTEM host needs explicit user consent, which the
        // control center obtains through UAC and this pipe observes as an
        // elevated sender token.
        HANDLE clientProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, FALSE, clientPid);
        if (clientProcess) {
            HANDLE token = nullptr;
            if (OpenProcessToken(clientProcess, TOKEN_QUERY, &token)) {
                TOKEN_ELEVATION elevation{};
                DWORD elevationSize = sizeof(elevation);
                client->elevated =
                    GetTokenInformation(token, TokenElevation, &elevation, sizeof(elevation), &elevationSize) &&
                    elevation.TokenIsElevated != 0;
                CloseHandle(token);
            }
            CloseHandle(clientProcess);
        }
        client->id = nextClientId_++;
        client->pipe = pipe;
        PipeClient* raw = client.get();
        remoteflash::log::info("service: control center connected (pipe client %llu)\n",
                               static_cast<unsigned long long>(raw->id));
        // Publish the client, queue its snapshot and start its threads in one
        // critical section. The reader calls dropClient() as soon as it fails,
        // so the runtime must not be able to reap - and destroy - the object
        // between the insertion and the thread members being assigned. After
        // this block the accept thread never touches the pointer again.
        {
            std::lock_guard out(outputMutex_);
            std::lock_guard lk(clientsMutex_);
            clients_.push_back(std::move(client));
            sendSnapshotLocked(raw);
            raw->writer = std::thread(&ServiceRuntime::clientWriter, this, raw);
            raw->reader = std::thread(&ServiceRuntime::clientReader, this, raw);
        }
        DWORD session = 0;
        ProcessIdToSessionId(GetCurrentProcessId(), &session);
    }
}

void ServiceRuntime::clientReader(PipeClient* client) {
    std::string pending;
    char buffer[4096];
    PipeOp op;
    for (;;) {
        DWORD count = 0;
        const BOOL ok = ReadFile(client->pipe, buffer, sizeof(buffer), &count, &op.overlapped());
        if (!op.run(client->pipe, ok, count) || count == 0)
            break;
        consumeLines(pending, {buffer, count}, [&](std::string line) {
            line = trimLine(std::move(line));
            if (!line.empty()) {
                std::lock_guard lk(commandsMutex_);
                commands_.push_back({std::move(line), client->elevated});
            }
        });
        if (pending.size() > 64 * 1024)
            pending.clear();
        if (wake_)
            SetEvent(wake_);
    }
    dropClient(client);
}

void ServiceRuntime::clientWriter(PipeClient* client) {
    PipeOp op;
    for (;;) {
        std::string line;
        {
            std::unique_lock lk(client->m);
            client->cv.wait(lk, [client] { return client->closing || !client->queue.empty(); });
            if (client->closing)
                return;
            line = std::move(client->queue.front());
            client->queue.pop_front();
        }
        DWORD written = 0;
        const BOOL ok =
            WriteFile(client->pipe, line.data(), static_cast<DWORD>(line.size()), &written, &op.overlapped());
        if (!op.run(client->pipe, ok, written) || written != line.size()) {
            remoteflash::log::info("service: pipe write failed (err %lu)\n", op.error());
            return;
        }
    }
}

void ServiceRuntime::enqueueLocked(PipeClient* client, const std::string& line) {
    bool overflow = false;
    {
        std::lock_guard lk(client->m);
        if (client->closing)
            return;
        if (client->queue.size() >= kClientQueueLimit) {
            client->closing = true;
            overflow = true;
        } else {
            std::string framed = line;
            framed.push_back('\n');
            client->queue.push_back(std::move(framed));
        }
    }
    if (overflow) {
        // A client that cannot drain its queue is broken; dropping it is
        // better than letting host output buffer without bound.
        client->cv.notify_all();
        if (client->pipe)
            DisconnectNamedPipe(client->pipe);
        return;
    }
    client->cv.notify_one();
}

void ServiceRuntime::broadcast(const std::string& line) {
    std::lock_guard lk(clientsMutex_);
    for (const auto& client : clients_)
        enqueueLocked(client.get(), line);
}

// One event can be about a session rather than the whole service: a client
// that connected from another session after the console check must not receive
// it. Pipe authorization and sharing rules are unaffected; this only narrows
// the recipients of this line.
void ServiceRuntime::broadcastToSession(DWORD session, const std::string& line) {
    std::lock_guard lk(clientsMutex_);
    for (const auto& client : clients_)
        if (client->session == session)
            enqueueLocked(client.get(), line);
}

// Caller holds outputMutex_ and clientsMutex_: the snapshot must reach the
// client before any broadcast that follows its registration.
void ServiceRuntime::sendSnapshotLocked(PipeClient* client) {
    for (const auto& line : logRing_)
        enqueueLocked(client, line);
    for (const auto& [name, value] : lastEvents_) {
        if (name == "incoming" &&
            (client->session != hostSession_ || client->session != WTSGetActiveConsoleSessionId()))
            continue;
        enqueueLocked(client, value.empty() ? "@event " + name : "@event " + name + " " + value);
    }
    const char* state = hostRunning_ ? "running" : (cfg_.wanted ? "starting" : "stopped");
    enqueueLocked(client, std::string("@event service ") + state);
}

void ServiceRuntime::dropClient(PipeClient* client) {
    remoteflash::log::info("service: dropping pipe client %llu\n", static_cast<unsigned long long>(client->id));
    {
        std::lock_guard lk(client->m);
        client->closing = true;
    }
    client->cv.notify_all();
    if (client->pipe) {
        CancelIoEx(client->pipe, nullptr);
        DisconnectNamedPipe(client->pipe);
    }
    std::lock_guard lk(clientsMutex_);
    const auto it = std::find_if(clients_.begin(), clients_.end(),
                                 [client](const std::unique_ptr<PipeClient>& c) { return c.get() == client; });
    if (it != clients_.end()) {
        retired_.push_back(std::move(*it));
        clients_.erase(it);
    }
}

bool ServiceRuntime::hasClients() {
    std::lock_guard lk(clientsMutex_);
    return !clients_.empty();
}

// The console session can move between two checks (fast user switching), so the
// retry decision asks per client instead of trusting the last observed console.
bool ServiceRuntime::hasClientInSession(DWORD session) {
    std::lock_guard lk(clientsMutex_);
    return std::any_of(clients_.begin(), clients_.end(),
                       [session](const std::unique_ptr<PipeClient>& client) { return client->session == session; });
}

void ServiceRuntime::dropClientsOutsideSession(DWORD consoleSession) {
    std::vector<PipeClient*> stale;
    {
        std::lock_guard lk(clientsMutex_);
        for (const auto& client : clients_) {
            if (consoleSession == 0xFFFFFFFF || client->session != consoleSession)
                stale.push_back(client.get());
        }
    }
    for (PipeClient* client : stale) {
        remoteflash::log::info("service: dropping pipe client %llu (session %lu left the console)\n",
                               static_cast<unsigned long long>(client->id), client->session);
        dropClient(client);
    }
}

void ServiceRuntime::reapClients() {
    std::vector<std::unique_ptr<PipeClient>> done;
    {
        std::lock_guard lk(clientsMutex_);
        for (auto it = retired_.begin(); it != retired_.end();) {
            PipeClient* c = it->get();
            const bool readerDone =
                c->reader.joinable() && WaitForSingleObject(c->reader.native_handle(), 0) == WAIT_OBJECT_0;
            const bool writerDone =
                c->writer.joinable() && WaitForSingleObject(c->writer.native_handle(), 0) == WAIT_OBJECT_0;
            if (readerDone && writerDone) {
                done.push_back(std::move(*it));
                it = retired_.erase(it);
            } else {
                ++it;
            }
        }
    }
    done.clear();  // joins the already-finished threads
}

void ServiceRuntime::closeAllClients() {
    std::vector<std::unique_ptr<PipeClient>> all;
    {
        std::lock_guard lk(clientsMutex_);
        for (const auto& client : clients_) {
            {
                std::lock_guard lk2(client->m);
                client->closing = true;
            }
            client->cv.notify_all();
            if (client->pipe) {
                CancelIoEx(client->pipe, nullptr);
                DisconnectNamedPipe(client->pipe);
            }
        }
        for (auto& client : retired_) {
            {
                std::lock_guard lk2(client->m);
                client->closing = true;
            }
            client->cv.notify_all();
            if (client->pipe)
                CancelIoEx(client->pipe, nullptr);
        }
        for (auto& client : clients_)
            all.push_back(std::move(client));
        for (auto& client : retired_)
            all.push_back(std::move(client));
        clients_.clear();
        retired_.clear();
    }
    all.clear();  // destructors join the threads; the pipes are already cancelled
}

// ---------------------------------------------------------------------------
// Commands and host output
// ---------------------------------------------------------------------------

void ServiceRuntime::handleCommand(const std::string& line, bool elevated) {
    if (line.empty())
        return;
    if (line == "account-pubkey" || line == "account-init-identity") {
        // The control center needs the host's ed25519 public key to claim an
        // account enrollment. The service owns the state directory, so it can
        // read identity.key even when the client cannot.
        const std::string path = stateDir_ + "\\identity.key";
        std::ifstream in(path, std::ios::binary);
        uint8_t key[remoteflash::relay::kIdentityKeySize]{};
        if (!in.read(reinterpret_cast<char*>(key), sizeof(key))) {
            uint8_t secret[64]{};
            if (line != "account-init-identity" || hostRunning_ || !cryptoInit() ||
                !loadOrCreateIdentityKey(key, secret)) {
                broadcast("@event service error account-identity-missing");
                return;
            }
        }
        const std::string encoded = base64Encode(key, sizeof(key));
        if (encoded.empty()) {
            broadcast("@event service error account-identity-missing");
            return;
        }
        broadcast("@event service account-pubkey " + encoded);
        return;
    }
    if (line == "account-status") {
        // The host state directory is the single source of truth for whether
        // this computer is enrolled; the control center only mirrors it.
        std::string deviceId = trimLine(readSmallFile(stateDir_ + "\\account.id"));
        std::string refresh = trimLine(readSmallFile(stateDir_ + "\\account.refresh"));
        const std::string certBytes = readSmallFile(stateDir_ + "\\account.cert");
        uint64_t expires = 0;
        remoteflash::relay::DeviceCertFields fields;
        if (certBytes.size() == remoteflash::relay::kDeviceCertSize &&
            remoteflash::relay::decodeDeviceCert(reinterpret_cast<const uint8_t*>(certBytes.data()), certBytes.size(),
                                                 fields))
            expires = fields.notAfter;
        if (deviceId.size() != remoteflash::relay::kIdSize || !remoteflash::relay::validId(deviceId.c_str()))
            deviceId = "-";
        if (!validRefreshToken(refresh))
            refresh = "-";
        broadcast("@event service account-status " + deviceId + " " + std::to_string(expires) + " " + refresh);
        return;
    }
    if (line.rfind("account-cert ", 0) == 0) {
        const std::vector<std::string> tokens = splitTokens(line);
        if (tokens.size() != 4) {
            broadcast("@event service error account-cert-invalid");
            return;
        }
        const std::string& encoded = tokens[1];
        const std::string& deviceId = tokens[2];
        const std::string& refresh = tokens[3];
        std::vector<uint8_t> cert;
        if (deviceId.size() != remoteflash::relay::kIdSize || !remoteflash::relay::validId(deviceId.c_str()) ||
            !validRefreshToken(refresh) || !base64Decode(encoded, cert) ||
            cert.size() != remoteflash::relay::kDeviceCertSize) {
            broadcast("@event service error account-cert-invalid");
            return;
        }
        if (!writeFileAtomic(stateDir_ + "\\account.cert", cert.data(), cert.size()) ||
            !writeFileAtomic(stateDir_ + "\\account.id", deviceId.data(), deviceId.size()) ||
            !writeFileAtomic(stateDir_ + "\\account.refresh", refresh.data(), refresh.size())) {
            broadcast("@event service error account-write-failed");
            return;
        }
        broadcast("@event service account-cert ok");
        return;
    }
    if (line == "account-clear") {
        DeleteFileA((stateDir_ + "\\account.cert").c_str());
        DeleteFileA((stateDir_ + "\\account.id").c_str());
        DeleteFileA((stateDir_ + "\\account.refresh").c_str());
        broadcast("@event service account-clear ok");
        return;
    }
    if (line == "restart") {
        restartHostForAccountChange();
        return;
    }
    if (line == "start" || line.rfind("start ", 0) == 0) {
        HostConfig next;
        if (!parseStart(line, next)) {
            broadcast("@event service error invalid-start");
            return;
        }
        if (!hostPi_.hProcess && !elevated && systemMode_) {
            // Starting the SYSTEM capture host is the privileged action; the
            // control center reacts to this by asking for UAC and re-sending
            // the same command from an elevated helper process. Console mode
            // is a developer harness (no SYSTEM token), so it stays usable
            // without elevation.
            remoteflash::log::info("service: rejecting unprivileged host start\n");
            broadcast("@event service error elevation-required");
            return;
        }
        const bool argsChanged = !cfg_.sameHostArgs(next);
        cfg_ = next;
        cfg_.wanted = true;
        saveConfig();
        if (hostPi_.hProcess && argsChanged) {
            remoteflash::log::info("service: configuration changed, restarting host\n");
            stopHost(true);
            hostRunning_ = false;
            nextRestartUs_ = remoteflash::nowUs();
            broadcast("@event service starting");
        } else if (!hostPi_.hProcess) {
            nextRestartUs_ = 0;
            broadcast("@event service starting");
        }
        if (wake_)
            SetEvent(wake_);
        return;
    }
    if (line == "stop") {
        cfg_.wanted = false;
        saveConfig();
        stopHost(true);
        hostRunning_ = false;
        broadcast("@event service stopped");
        return;
    }
    if (line == "rotate") {
        writeHostStdin("rotate\n");
        return;
    }
    if (line.starts_with("disconnect ")) {
        writeHostStdin(line + "\n");
        return;
    }
    if (line.rfind("permanent ", 0) == 0) {
        setPermanent(line.substr(std::strlen("permanent ")));
        return;
    }
    if (line == "permanent") {
        setPermanent({});
        return;
    }
    if (line == "tempmode after-use" || line == "tempmode daily") {
        cfg_.tempPasswordMode = line == "tempmode daily" ? 1 : 0;
        saveConfig();
        writeHostStdin(cfg_.tempPasswordMode ? "tempmode daily\n" : "tempmode after-use\n");
        return;
    }
}

void ServiceRuntime::handleHostLine(const std::string& line) {
    if (line.empty())
        return;
    if (line.starts_with("@service ")) {
        // Internal host->service control lines stay out of the control-center
        // stream and never enter the log ring.
        if (line == "@service sas")
            sendSecureAttention();
        return;
    }
    const std::string_view incoming = "@event incoming";
    if (line == incoming || (line.starts_with(incoming) && line[incoming.size()] == ' ')) {
        std::lock_guard out(outputMutex_);
        if (hostSession_ == 0xFFFFFFFF || hostSession_ != WTSGetActiveConsoleSessionId())
            return;
        updateEvent(lastEvents_, line);
        std::lock_guard lk(clientsMutex_);
        for (const auto& client : clients_)
            if (client->session == hostSession_)
                enqueueLocked(client.get(), line);
        return;
    }
    if (line.rfind(remoteflash::log::kEventPrefix, 0) == 0) {
        std::lock_guard lk(outputMutex_);
        updateEvent(lastEvents_, line);
    } else if (line.rfind("access password:", 0) != 0) {
        std::lock_guard lk(outputMutex_);
        logRing_.push_back(line);
        while (logRing_.size() > kLogRingLines)
            logRing_.pop_front();
    }
    broadcast(line);
}

// ---------------------------------------------------------------------------
// Host lifecycle
// ---------------------------------------------------------------------------

std::string ServiceRuntime::configPath() const {
    return stateDir_ + "\\service.ini";
}

std::string ServiceRuntime::permanentPath() const {
    return stateDir_ + "\\permanent.dat";
}

void ServiceRuntime::loadConfig() {
    cfg_ = HostConfig{};
    std::ifstream in(configPath());
    std::string line;
    while (std::getline(in, line)) {
        line = trimLine(line);
        const size_t eq = line.find('=');
        if (eq == std::string::npos)
            continue;
        const std::string key = line.substr(0, eq);
        const std::string value = line.substr(eq + 1);
        readConfigField(cfg_, key, value, ConfigFormat::Ini);
    }
    if (!validHostConfig(cfg_, false))
        cfg_ = HostConfig{};
}

void ServiceRuntime::saveConfig() const {
    std::error_code ec;
    std::filesystem::create_directories(stateDir_, ec);
    const std::string tmp = configPath() + ".tmp";
    {
        std::ofstream out(tmp, std::ios::trunc);
        if (!out)
            return;
        writeConfigFields(out, cfg_, ConfigFormat::Ini);
    }
    MoveFileExA(tmp.c_str(), configPath().c_str(), MOVEFILE_REPLACE_EXISTING);
}

std::string ServiceRuntime::loadPermanent() const {
    std::ifstream in(permanentPath(), std::ios::binary);
    if (!in)
        return {};
    std::string blob((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
    if (blob.empty())
        return {};
    DATA_BLOB input{static_cast<DWORD>(blob.size()), reinterpret_cast<BYTE*>(blob.data())};
    DATA_BLOB output{};
    if (!CryptUnprotectData(&input, nullptr, nullptr, nullptr, nullptr, 0, &output))
        return {};
    std::string password(reinterpret_cast<const char*>(output.pbData), output.cbData);
    SecureZeroMemory(output.pbData, output.cbData);
    LocalFree(output.pbData);
    return password;
}

void ServiceRuntime::setPermanent(const std::string& password) {
    if (!password.empty() && (password.size() < 4 || password.size() > 32)) {
        broadcast("@event service error invalid-password");
        return;
    }
    permanent_ = password;
    if (password.empty()) {
        DeleteFileA(permanentPath().c_str());
    } else {
        DATA_BLOB input{static_cast<DWORD>(password.size()),
                        reinterpret_cast<BYTE*>(const_cast<char*>(password.data()))};
        DATA_BLOB output{};
        if (CryptProtectData(&input, L"remoteflash", nullptr, nullptr, nullptr, CRYPTPROTECT_LOCAL_MACHINE, &output)) {
            std::ofstream out(permanentPath(), std::ios::binary | std::ios::trunc);
            if (out)
                out.write(reinterpret_cast<const char*>(output.pbData), output.cbData);
            SecureZeroMemory(output.pbData, output.cbData);
            LocalFree(output.pbData);
        }
    }
    if (hostPi_.hProcess)
        writeHostStdin(password.empty() ? "permanent\n" : "permanent " + password + "\n");
}

std::wstring ServiceRuntime::hostExecutablePath() const {
    wchar_t module[MAX_PATH] = {};
    if (!GetModuleFileNameW(nullptr, module, MAX_PATH))
        return {};
    std::filesystem::path path(module);
    path = path.parent_path() / L"remoteflash_host.exe";
    return path.wstring();
}

void ServiceRuntime::writeHostStdin(const std::string& line) {
    std::lock_guard lk(stdinMutex_);
    if (!hostStdin_)
        return;
    DWORD written = 0;
    if (!WriteFile(hostStdin_, line.data(), static_cast<DWORD>(line.size()), &written, nullptr) ||
        written != line.size())
        remoteflash::log::debug("service: host stdin write failed (%lu)\n", GetLastError());
}
void ServiceRuntime::readHostLoop() {
    std::string pending;
    char buffer[4096];
    DWORD count = 0;
    while (ReadFile(hostStdout_, buffer, sizeof(buffer), &count, nullptr) && count > 0) {
        consumeLines(pending, {buffer, count}, [&](std::string line) { handleHostLine(trimLine(std::move(line))); });
        if (pending.size() > 64 * 1024)
            pending.clear();
    }
}

bool ServiceRuntime::sendSecureAttention() {
    if (!systemMode_ || !hostPi_.hProcess) {
        remoteflash::log::warn("service: secure attention requested outside a running service host\n");
        return false;
    }
    if (!softwareSasAllowed()) {
        remoteflash::log::warn("service: software SAS is disabled by policy (SoftwareSASGeneration must be 1 or 3)\n");
        return false;
    }
    enablePrivilege(L"SeTcbPrivilege");
    const HMODULE sas = LoadLibraryExW(L"sas.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!sas) {
        remoteflash::log::error("service: sas.dll unavailable (error %lu)\n", GetLastError());
        return false;
    }
    using SendSasFn = void(WINAPI*)(BOOL);
    const auto sendSas = reinterpret_cast<SendSasFn>(GetProcAddress(sas, "SendSAS"));
    if (!sendSas) {
        FreeLibrary(sas);
        remoteflash::log::error("service: sas.dll has no SendSAS\n");
        return false;
    }
    // SendSAS simulates the sequence in the session of the impersonated token.
    // The service sits in session 0; impersonate the console-session host token
    // so the sequence lands on the active desktop/lock screen.
    HANDLE processToken = nullptr;
    HANDLE impersonation = nullptr;
    bool ok = false;
    if (OpenProcessToken(hostPi_.hProcess, TOKEN_DUPLICATE | TOKEN_QUERY, &processToken) &&
        DuplicateTokenEx(processToken, TOKEN_IMPERSONATE | TOKEN_QUERY, nullptr, SecurityImpersonation,
                         TokenImpersonation, &impersonation)) {
        if (SetThreadToken(nullptr, impersonation)) {
            sendSas(FALSE);
            RevertToSelf();
            ok = true;
        } else {
            remoteflash::log::warn("service: cannot impersonate host token for SAS (error %lu)\n", GetLastError());
        }
    } else {
        remoteflash::log::warn("service: cannot open host token for SAS (error %lu)\n", GetLastError());
    }
    if (impersonation)
        CloseHandle(impersonation);
    if (processToken)
        CloseHandle(processToken);
    FreeLibrary(sas);
    if (ok)
        remoteflash::log::info("service: sent secure attention sequence\n");
    return ok;
}

bool ServiceRuntime::launchHost(std::string& error) {
    if (!enablePrivilege(L"SeAssignPrimaryTokenPrivilege"))
        remoteflash::log::warn("service: SeAssignPrimaryTokenPrivilege unavailable\n");
    if (!enablePrivilege(L"SeIncreaseQuotaPrivilege"))
        remoteflash::log::warn("service: SeIncreaseQuotaPrivilege unavailable\n");
    enablePrivilege(L"SeTcbPrivilege");

    const std::wstring exe = hostExecutablePath();
    if (exe.empty()) {
        error = "host executable path unknown";
        return false;
    }
    if (GetFileAttributesW(exe.c_str()) == INVALID_FILE_ATTRIBUTES) {
        error = "remoteflash_host.exe missing next to the service";
        return false;
    }

    SECURITY_ATTRIBUTES sa{sizeof(sa), nullptr, TRUE};
    ChildLaunchResources resources;
    auto& [outRead, outWrite, inRead, inWrite, processToken, primaryToken, userToken, environment] = resources;
    if (!CreatePipe(&outRead, &outWrite, &sa, 0)) {
        error = "CreatePipe(stdout) failed";
        return false;
    }
    if (!CreatePipe(&inRead, &inWrite, &sa, 0)) {
        error = "CreatePipe(stdin) failed";
        return false;
    }
    SetHandleInformation(outRead, HANDLE_FLAG_INHERIT, 0);
    SetHandleInformation(inWrite, HANDLE_FLAG_INHERIT, 0);

    if (!OpenProcessToken(
            GetCurrentProcess(),
            TOKEN_DUPLICATE | TOKEN_ASSIGN_PRIMARY | TOKEN_QUERY | TOKEN_ADJUST_DEFAULT | TOKEN_ADJUST_SESSIONID,
            &processToken) ||
        !DuplicateTokenEx(processToken, MAXIMUM_ALLOWED, nullptr, SecurityImpersonation, TokenPrimary, &primaryToken)) {
        error = "cannot duplicate the service token";
        return false;
    }

    DWORD session = WTSGetActiveConsoleSessionId();
    if (session == 0xFFFFFFFF)
        session = 0;
    if (session != 0 && !SetTokenInformation(primaryToken, TokenSessionId, &session, sizeof(session))) {
        if (systemMode_) {
            error = "SetTokenInformation(TokenSessionId) failed";
            return false;
        }
        remoteflash::log::warn("service: console mode, cannot set token session (error %lu)\n", GetLastError());
    }
    if (session != 0)
        WTSQueryUserToken(session, &userToken);
    if (!CreateEnvironmentBlock(&environment, userToken ? userToken : primaryToken, FALSE))
        environment = nullptr;

    std::wstring cmdline = L"\"" + exe + L"\"";
    std::vector<std::string> args = hostArgs(cfg_, stateDir_);
    if (systemMode_)
        args.emplace_back("--service-sas");
    else
        args.emplace_back("--no-harden-state");
    for (const std::string& arg : args)
        cmdline += L" \"" + widen(arg) + L"\"";

    STARTUPINFOEXW si{};
    si.StartupInfo.cb = sizeof(si);
    si.StartupInfo.dwFlags = STARTF_USESTDHANDLES;
    si.StartupInfo.hStdInput = inRead;
    si.StartupInfo.hStdOutput = outWrite;
    si.StartupInfo.hStdError = outWrite;
    si.StartupInfo.lpDesktop = const_cast<LPWSTR>(L"winsta0\\default");

    // Inherit exactly the two std handles, never the pipe-server handles.
    SIZE_T attributeBytes = 0;
    InitializeProcThreadAttributeList(nullptr, 1, 0, &attributeBytes);
    std::vector<BYTE> attributeBuffer(attributeBytes);
    auto* attributes = reinterpret_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(attributeBuffer.data());
    bool attributeOk = InitializeProcThreadAttributeList(attributes, 1, 0, &attributeBytes) != FALSE;
    HANDLE inherit[2] = {inRead, outWrite};
    if (attributeOk)
        attributeOk = UpdateProcThreadAttribute(attributes, 0, PROC_THREAD_ATTRIBUTE_HANDLE_LIST, inherit,
                                                sizeof(inherit), nullptr, nullptr) != FALSE;
    si.lpAttributeList = attributeOk ? attributes : nullptr;

    const DWORD flags =
        (attributeOk ? EXTENDED_STARTUPINFO_PRESENT : 0) | CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW;
    const std::wstring workingDir = std::filesystem::path(exe).parent_path().wstring();
    BOOL ok = CreateProcessAsUserW(primaryToken, exe.c_str(), cmdline.data(), nullptr, nullptr, TRUE, flags,
                                   environment, workingDir.c_str(), &si.StartupInfo, &hostPi_);
    if (!ok && !systemMode_) {
        // Console mode (developer run of the broker, not a service): fall back
        // to a plain child process in the caller's own session.
        ok = CreateProcessW(exe.c_str(), cmdline.data(), nullptr, nullptr, TRUE, flags, environment, workingDir.c_str(),
                            &si.StartupInfo, &hostPi_);
    }
    if (attributeOk)
        DeleteProcThreadAttributeList(attributes);

    if (!ok) {
        error = "CreateProcessAsUser failed (" + std::to_string(GetLastError()) + ")";
        return false;
    }

    {
        std::lock_guard lk(stdinMutex_);
        hostStdin_ = std::exchange(inWrite, nullptr);
    }
    hostStdout_ = std::exchange(outRead, nullptr);
    resources.close();
    {
        std::lock_guard lk(outputMutex_);
        hostSession_ = session;
    }
    hostRunning_ = true;
    startedUs_ = remoteflash::nowUs();
    hostReader_ = std::thread(&ServiceRuntime::readHostLoop, this);
    if (!permanent_.empty())
        writeHostStdin("permanent " + permanent_ + "\n");
    return true;
}

DWORD ServiceRuntime::reapHost() {
    if (!hostPi_.hProcess)
        return 0;
    DWORD code = 0;
    GetExitCodeProcess(hostPi_.hProcess, &code);
    if (hostReader_.joinable())
        hostReader_.join();
    {
        std::lock_guard lk(stdinMutex_);
        if (hostStdin_) {
            CloseHandle(hostStdin_);
            hostStdin_ = nullptr;
        }
    }
    if (hostStdout_) {
        CloseHandle(hostStdout_);
        hostStdout_ = nullptr;
    }
    CloseHandle(hostPi_.hThread);
    CloseHandle(hostPi_.hProcess);
    hostPi_ = {};
    hostRunning_ = false;
    clearIncomingSessions();
    return code;
}

void ServiceRuntime::clearIncomingSessions() {
    std::lock_guard lk(outputMutex_);
    hostSession_ = 0xFFFFFFFF;
    std::erase_if(lastEvents_, [](const auto& event) { return event.first == "incoming"; });
}

void ServiceRuntime::stopHost(bool graceful) {
    if (!hostPi_.hProcess)
        return;
    clearIncomingSessions();
    if (graceful)
        writeHostStdin("quit\n");
    if (WaitForSingleObject(hostPi_.hProcess, graceful ? 2000 : 0) != WAIT_OBJECT_0) {
        TerminateProcess(hostPi_.hProcess, 1);
        WaitForSingleObject(hostPi_.hProcess, 1000);
    }
    reapHost();
}

void ServiceRuntime::restartHostForAccountChange() {
    // account.cert is read once at host startup. The service already owns the
    // privileged host, so relaunching it needs no new elevation consent.
    if (!hostPi_.hProcess)
        return;
    stopHost(true);
    hostRunning_ = false;
    nextRestartUs_ = remoteflash::nowUs();
    broadcast("@event service starting");
}

void ServiceRuntime::reconcile() {
    const uint64_t now = remoteflash::nowUs();

    // Fast user switching moves the console to another session. Clients from
    // the previous session lose their right to drive this machine (they would
    // otherwise control whoever is at the keyboard now). This runs before the
    // host-exit branch: a restart may only be announced to the control centers
    // that are still allowed to drive the active console.
    const DWORD consoleSession = WTSGetActiveConsoleSessionId();
    if (consoleSession != lastConsoleSession_) {
        lastConsoleSession_ = consoleSession;
        dropClientsOutsideSession(consoleSession);
    }

    // Reap an exited host before anything else can stop or replace it, so its
    // exit code still reaches the log and the retry decision below.
    bool exited = false;
    DWORD exitCode = 0;
    bool retryScheduled = false;
    if (hostPi_.hProcess && WaitForSingleObject(hostPi_.hProcess, 0) == WAIT_OBJECT_0) {
        exited = true;
        const bool stable = now - startedUs_ > kStableRunUs;
        exitCode = reapHost();
        // The exit code belongs in the log, not in a state the control center
        // could act on.
        remoteflash::log::info("service: host exited with code %lu\n", exitCode);
        if (cfg_.wanted) {
            if (!stable) {
                const int delay = kBackoffs[std::min(restartIndex_, static_cast<int>(kBackoffCount) - 1)];
                restartIndex_ = std::min(restartIndex_ + 1, static_cast<int>(kBackoffCount) - 1);
                nextRestartUs_ = now + static_cast<uint64_t>(delay) * 1'000'000;
            } else {
                restartIndex_ = 0;
                nextRestartUs_ = now + 1'000'000;
            }
            retryScheduled = true;
        }
    }

    // The host belongs to the control center: no connected control center means
    // no sharing. Quitting the app (or a crash) therefore stops the background
    // host exactly like portable mode, instead of leaving a SYSTEM capture host
    // running behind the user's back.
    if (cfg_.wanted && !hasClients()) {
        remoteflash::log::info("service: no control center connected, stopping host\n");
        cfg_.wanted = false;
        saveConfig();
        stopHost(true);
    }

    // Announce the exit only after the conditions above are settled, and promise
    // a restart only when the service really scheduled one: sharing still
    // wanted, a control center on the active console and a console session that
    // can host the capture. Otherwise the host is down for good and the control
    // center must not show "will restart automatically" (a bare "exited" from an
    // older service carries the same meaning, but that service cannot say so).
    if (exited) {
        // reapHost() waits for the host process to finish, so the console can
        // move while that join runs. Re-read it here: the promise is only valid
        // for the session that is still at the keyboard, and a client from the
        // session the console moved to must not treat it as its own restart.
        const DWORD currentConsole = WTSGetActiveConsoleSessionId();
        const bool validConsole = consoleSessionValid(consoleSession);
        const HostExitDecision decision{
            .retryScheduled = retryScheduled,
            .wanted = cfg_.wanted,
            .consoleSessionValid = validConsole,
            .consoleUnchanged = currentConsole == consoleSession,
            .hasClientInSession = validConsole && hasClientInSession(consoleSession),
        };
        const bool retrying = hostExitPromisesRestart(decision);
        if (retrying) {
            broadcastToSession(consoleSession,
                               "@event service " + hostExitEvent(true, static_cast<std::uint32_t>(exitCode)));
        } else {
            // Do not leave the previous state on screen: the host is not
            // running. When sharing is still wanted the tail below re-announces
            // "waiting-session", so re-send that one too.
            waitingSessionReported_ = false;
            broadcast("@event service " + hostExitEvent(false, static_cast<std::uint32_t>(exitCode)));
        }
    }

    if (!cfg_.wanted) {
        if (hostPi_.hProcess) {
            stopHost(true);
            broadcast("@event service stopped");
        }
        return;
    }
    if (consoleSession == 0xFFFFFFFF) {
        if (!waitingSessionReported_) {
            broadcast("@event service waiting-session");
            waitingSessionReported_ = true;
        }
        return;
    }
    waitingSessionReported_ = false;

    if (hostPi_.hProcess && hostSession_ != consoleSession) {
        // Logon/logoff moves the console to a new session; the old host belongs
        // to the old session's desktop and cannot be repointed.
        remoteflash::log::info("service: console session changed to %lu, relaunching host\n", consoleSession);
        stopHost(true);
        nextRestartUs_ = now;
        broadcast("@event service starting");
    }

    if (!hostPi_.hProcess && now >= nextRestartUs_) {
        std::string error;
        if (launchHost(error)) {
            restartIndex_ = 0;
            broadcast("@event service running");
            remoteflash::log::info("service: host started in session %lu (pid %lu)\n", consoleSession,
                                   hostPi_.dwProcessId);
        } else {
            const int delay = kBackoffs[std::min(restartIndex_, static_cast<int>(kBackoffCount) - 1)];
            restartIndex_ = std::min(restartIndex_ + 1, static_cast<int>(kBackoffCount) - 1);
            nextRestartUs_ = now + static_cast<uint64_t>(delay) * 1'000'000;
            remoteflash::log::error("service: host launch failed: %s (retry in %d s)\n", error.c_str(), delay);
            broadcast("@event service failed " + error);
        }
    }
}

}  // namespace remoteflash::service
