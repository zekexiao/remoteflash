#pragma once

#include <windows.h>

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <utility>
#include <vector>

#include "service_protocol.h"

namespace remoteflash::service {

// One named-pipe client (a control center instance). The runtime owns the
// object; the reader/writer threads and the accept thread only hold a raw
// pointer. Destruction therefore always happens on the runtime thread: the
// accept thread is joined first, and a retired client is only released after
// both of its threads have exited.
struct PipeClient {
    ~PipeClient();

    uint64_t id = 0;
    HANDLE pipe = nullptr;
    // Session of the control center process that connected. The pipe refuses
    // clients from any session other than the active console session, and
    // re-checks when the console moves (fast user switching).
    DWORD session = 0;
    // Token elevation of the connecting process. Launching the SYSTEM host
    // requires an elevated sender (the control center's UAC helper).
    bool elevated = false;
    std::thread reader;
    std::thread writer;
    std::mutex m;
    std::condition_variable cv;
    std::deque<std::string> queue;
    bool closing = false;

    void beginClose(bool disconnect = true) {
        {
            std::lock_guard lk(m);
            closing = true;
        }
        cv.notify_all();
        if (pipe) {
            CancelIoEx(pipe, nullptr);
            if (disconnect)
                DisconnectNamedPipe(pipe);
        }
    }
};

// Owns the single host process, the session watch, the persisted configuration
// and the pipe broker. All state transitions run on one worker thread run();
// pipe reader threads only hand command lines over.
class ServiceRuntime {
public:
    ServiceRuntime();
    ~ServiceRuntime();

    ServiceRuntime(const ServiceRuntime&) = delete;
    ServiceRuntime& operator=(const ServiceRuntime&) = delete;

    // True when started by the SCM as LocalSystem (session launch via
    // CreateProcessAsUser). Console mode leaves it false and falls back to a
    // plain CreateProcess so the broker can be exercised without install.
    void setSystemMode(bool system) { systemMode_ = system; }

    // Creates/restricts the state directory, loads the persisted configuration
    // and starts the pipe server. The host process starts later, from run().
    bool start(std::string& error);

    // Worker loop, returns after requestStop().
    void run();

    void requestStop();

    // Wakes the worker early (session-change notification from the SCM).
    void notify();

private:
    void acceptLoop();
    void clientReader(PipeClient* client);
    void clientWriter(PipeClient* client);
    void enqueueLocked(PipeClient* client, const std::string& line);
    void broadcast(const std::string& line);
    void broadcastToSession(DWORD session, const std::string& line);
    void sendSnapshotLocked(PipeClient* client);
    void dropClient(PipeClient* client);
    void reapClients();
    void closeAllClients();

    void handleCommand(const std::string& line, bool elevated, DWORD session);
    void handleHostLine(const std::string& line);
    void restartHostForAccountChange();

    void reconcile();
    bool hasClients();
    bool hasClientInSession(DWORD session);
    void dropClientsOutsideSession(DWORD consoleSession);
    bool launchHost(std::string& error);
    void stopHost(bool graceful);
    DWORD reapHost();
    void clearIncomingSessions();
    void writeHostStdin(const std::string& line);
    void readHostLoop();
    bool sendSecureAttention();

    void loadConfig();
    void saveConfig() const;
    void setPermanent(const std::string& password);
    std::string loadPermanent() const;
    std::string permanentPath() const;
    std::string configPath() const;
    std::wstring hostExecutablePath() const;

    std::string stateDir_;
    HostConfig cfg_;
    std::string permanent_;
    bool systemMode_ = false;
    std::atomic<bool> hostRunning_{false};

    HANDLE wake_ = nullptr;
    std::atomic<bool> stop_{false};
    PSECURITY_DESCRIPTOR pipeSd_ = nullptr;

    std::thread acceptThread_;
    std::mutex acceptMutex_;
    HANDLE acceptPipe_ = nullptr;

    std::mutex commandsMutex_;
    struct Command {
        std::string line;
        bool elevated = false;
        DWORD session = kInvalidConsoleSession;
    };
    std::deque<Command> commands_;

    std::mutex clientsMutex_;
    std::vector<std::unique_ptr<PipeClient>> clients_;
    std::vector<std::unique_ptr<PipeClient>> retired_;
    uint64_t nextClientId_ = 1;

    std::mutex outputMutex_;
    std::deque<std::string> logRing_;
    std::vector<std::pair<std::string, std::string>> lastEvents_;

    PROCESS_INFORMATION hostPi_{};
    HANDLE hostStdin_ = nullptr;
    HANDLE hostStdout_ = nullptr;
    std::mutex stdinMutex_;
    std::thread hostReader_;
    DWORD hostSession_ = 0xFFFFFFFF;  // writes and pipe-thread reads under outputMutex_
    DWORD lastConsoleSession_ = 0xFFFFFFFF;
    int restartIndex_ = 0;
    uint64_t nextRestartUs_ = 0;
    uint64_t startedUs_ = 0;
    bool waitingSessionReported_ = false;
};

}  // namespace remoteflash::service
