// remoteflash_service.exe - Windows service entry point.
//
// The service exists for the cases a per-user host cannot cover: it supervises
// a SYSTEM host process inside the active console session, so capture and input
// keep working on the lock screen and on UAC prompts. (The sign-in screen after
// logoff would need a persistent background agent: the control center that
// grants consent does not run there.) The host's existing stdin/stdout protocol
// is untouched; the service is simply its parent, and it brokers that channel
// to the control center over an ACL-restricted named pipe.

#include <windows.h>
#include <wtsapi32.h>

#include <cstdio>
#include <cstdlib>
#include <filesystem>
#include <memory>
#include <string>

#include "../utf8_conv.h"
#include "remoteflash/log.h"
#include "service.h"
#include "service_protocol.h"
#include "state_dir.h"

using namespace remoteflash::service;

namespace {

SERVICE_STATUS_HANDLE g_statusHandle = nullptr;
SERVICE_STATUS g_status{};
std::unique_ptr<ServiceRuntime> g_runtime;

void report(DWORD state, DWORD exitCode = NO_ERROR, DWORD waitHint = 0) {
    static DWORD checkpoint = 1;
    g_status.dwServiceType = SERVICE_WIN32_OWN_PROCESS;
    g_status.dwCurrentState = state;
    g_status.dwControlsAccepted =
        state == SERVICE_RUNNING ? (SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN | SERVICE_ACCEPT_SESSIONCHANGE) : 0;
    g_status.dwWin32ExitCode = exitCode;
    g_status.dwWaitHint = waitHint;
    g_status.dwCheckPoint = (state == SERVICE_START_PENDING || state == SERVICE_STOP_PENDING) ? checkpoint++ : 0;
    if (g_statusHandle)
        SetServiceStatus(g_statusHandle, &g_status);
}

DWORD WINAPI handlerEx(DWORD control, DWORD eventType, void*, void*) {
    switch (control) {
    case SERVICE_CONTROL_STOP:
    case SERVICE_CONTROL_SHUTDOWN:
        report(SERVICE_STOP_PENDING, NO_ERROR, 3000);
        if (g_runtime)
            g_runtime->requestStop();
        return NO_ERROR;
    case SERVICE_CONTROL_SESSIONCHANGE:
        // Polling would catch this within 500 ms; the notification just makes
        // logon/logoff transitions immediate.
        if (g_runtime && (eventType == WTS_SESSION_LOGON || eventType == WTS_SESSION_LOGOFF ||
                          eventType == WTS_SESSION_LOCK || eventType == WTS_SESSION_UNLOCK ||
                          eventType == WTS_CONSOLE_CONNECT || eventType == WTS_CONSOLE_DISCONNECT))
            g_runtime->notify();
        return NO_ERROR;
    case SERVICE_CONTROL_INTERROGATE: return NO_ERROR;
    default: return ERROR_CALL_NOT_IMPLEMENTED;
    }
}

void initServiceLogging() {
    remoteflash::state::setDir(kDefaultStateDir);
    // Restrict before the log directory is created so log files inherit the
    // protected DACL rather than ProgramData's default Users-read.
    remoteflash::state::hardenAcl(kDefaultStateDir);
    // The service keeps its historical seven-day retention; host processes
    // launched for it keep the 31-day host log in the same protected directory.
    remoteflash::log::init("service", std::filesystem::path(kDefaultStateDir) / "logs");
}

void WINAPI serviceMain(DWORD, LPWSTR*) {
    g_statusHandle = RegisterServiceCtrlHandlerExW(kServiceName, handlerEx, nullptr);
    if (!g_statusHandle)
        return;
    g_status = {};
    report(SERVICE_START_PENDING, NO_ERROR, 5000);

    initServiceLogging();
    g_runtime = std::make_unique<ServiceRuntime>();
    g_runtime->setSystemMode(true);
    std::string error;
    if (!g_runtime->start(error)) {
        remoteflash::log::error("service: start failed: %s\n", error.c_str());
        report(SERVICE_STOPPED, ERROR_SERVICE_SPECIFIC_ERROR);
        return;
    }
    report(SERVICE_RUNNING);
    g_runtime->run();
    g_runtime.reset();
    report(SERVICE_STOPPED);
}

BOOL WINAPI consoleCtrl(DWORD) {
    if (g_runtime)
        g_runtime->requestStop();
    return TRUE;
}

int runConsole(const std::string& stateDir) {
    SetConsoleCtrlHandler(consoleCtrl, TRUE);
    remoteflash::state::setDir(stateDir.empty() ? kDefaultStateDir : stateDir);
    // Console mode is a developer harness: keep the state directory writable
    // by the invoking user so the host it launches can create identity.key.
    // The installed service hardens the same directory in ServiceRuntime.
    remoteflash::log::init("service", std::filesystem::path(remoteflash::state::dir()) / "logs");
    // service_yyyy-MM-dd.log keeps seven days; host_yyyy-MM-dd.log is written
    // by the child host with 31-day retention.
    g_runtime = std::make_unique<ServiceRuntime>();
    // Console mode is a developer harness: no SCM, no SYSTEM token. Host
    // launches fall back to CreateProcess in the caller's own session.
    g_runtime->setSystemMode(false);
    std::string error;
    if (!g_runtime->start(error)) {
        std::fprintf(stderr, "service start failed: %s\n", error.c_str());
        return 1;
    }
    std::printf("remoteflash service (console mode) running, state dir %s\n", remoteflash::state::dir().c_str());
    g_runtime->run();
    g_runtime.reset();
    return 0;
}

std::wstring queryServiceBinaryPath() {
    wchar_t module[MAX_PATH] = {};
    if (!GetModuleFileNameW(nullptr, module, MAX_PATH))
        return {};
    return std::wstring(L"\"") + module + L"\"";
}

void configureFailureActions(SC_HANDLE service) {
    // Restart a crashed service, so a bug cannot silently disable pre-login
    // access until the next boot.
    SC_ACTION actions[3] = {{SC_ACTION_RESTART, 5000}, {SC_ACTION_RESTART, 15000}, {SC_ACTION_RESTART, 60000}};
    SERVICE_FAILURE_ACTIONSW failure{};
    failure.dwResetPeriod = 3600;
    failure.cActions = 3;
    failure.lpsaActions = actions;
    ChangeServiceConfig2W(service, SERVICE_CONFIG_FAILURE_ACTIONS, &failure);
}

void copyIfMissing(const std::filesystem::path& source, const std::filesystem::path& target) {
    std::error_code ec;
    if (source.empty() || !std::filesystem::exists(source, ec) || std::filesystem::exists(target, ec))
        return;
    std::filesystem::copy_file(source, target, std::filesystem::copy_options::none, ec);
    if (!ec)
        remoteflash::log::info("service: migrated %s\n", target.filename().string().c_str());
}

int installService() {
    initServiceLogging();
    std::filesystem::create_directories(kDefaultStateDir);
    remoteflash::state::hardenAcl(kDefaultStateDir);

    // Preserve the installing user's identity and temporary password: the
    // identity key is pinned by clients (TOFU), so regenerating it would break
    // every existing trusted connection.
    if (const char* appdata = std::getenv("APPDATA"); appdata && *appdata) {
        const std::filesystem::path source = std::filesystem::path(appdata) / "remoteflash";
        const std::filesystem::path target = kDefaultStateDir;
        copyIfMissing(source / "device.id", target / "device.id");
        copyIfMissing(source / "identity.key", target / "identity.key");
        copyIfMissing(source / "password.dat", target / "password.dat");
    }

    SC_HANDLE scm = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_ALL_ACCESS);
    if (!scm) {
        remoteflash::log::error("service: OpenSCManager failed (%lu); run elevated\n", GetLastError());
        return 1;
    }
    const std::wstring binary = queryServiceBinaryPath();
    SC_HANDLE service = CreateServiceW(scm, kServiceName, kServiceDisplayName, SERVICE_ALL_ACCESS,
                                       SERVICE_WIN32_OWN_PROCESS, SERVICE_AUTO_START, SERVICE_ERROR_NORMAL,
                                       binary.c_str(), nullptr, nullptr, nullptr, L"LocalSystem", nullptr);
    bool ok = service != nullptr;
    if (!service && GetLastError() == ERROR_SERVICE_EXISTS) {
        service = OpenServiceW(scm, kServiceName, SERVICE_ALL_ACCESS);
        if (service) {
            ChangeServiceConfigW(service, SERVICE_NO_CHANGE, SERVICE_AUTO_START, SERVICE_NO_CHANGE, binary.c_str(),
                                 nullptr, nullptr, nullptr, nullptr, nullptr, nullptr);
            ok = true;
        }
    }
    if (!ok || !service) {
        remoteflash::log::error("service: create/open failed (%lu)\n", GetLastError());
        CloseServiceHandle(scm);
        return 1;
    }

    SERVICE_DESCRIPTIONW description{};
    description.lpDescription = const_cast<LPWSTR>(
        L"Runs the remoteflash host in the active console session so remote control works "
        L"before logon and on the secure desktop.");
    ChangeServiceConfig2W(service, SERVICE_CONFIG_DESCRIPTION, &description);
    configureFailureActions(service);

    if (!StartServiceW(service, 0, nullptr) && GetLastError() != ERROR_SERVICE_ALREADY_RUNNING)
        remoteflash::log::error("service: StartService failed (%lu)\n", GetLastError());
    CloseServiceHandle(service);
    CloseServiceHandle(scm);
    remoteflash::log::info("service: installed\n");
    return 0;
}

int uninstallService() {
    initServiceLogging();
    SC_HANDLE scm = OpenSCManagerW(nullptr, nullptr, SC_MANAGER_CONNECT);
    if (!scm)
        return 1;
    SC_HANDLE service = OpenServiceW(scm, kServiceName, SERVICE_STOP | DELETE | SERVICE_QUERY_STATUS);
    if (!service) {
        CloseServiceHandle(scm);
        return GetLastError() == ERROR_SERVICE_DOES_NOT_EXIST ? 0 : 1;
    }
    SERVICE_STATUS status{};
    ControlService(service, SERVICE_CONTROL_STOP, &status);
    for (int i = 0; i < 50 && status.dwCurrentState != SERVICE_STOPPED; ++i) {
        Sleep(100);
        if (!QueryServiceStatus(service, &status))
            break;
    }
    const bool ok = DeleteService(service) != FALSE;
    CloseServiceHandle(service);
    CloseServiceHandle(scm);
    remoteflash::log::info("service: %s\n", ok ? "uninstalled" : "uninstall failed");
    return ok ? 0 : 1;
}

void printUsage() {
    std::printf(
        "usage: remoteflash_service [--install | --uninstall | --console [--state-dir DIR]]\n"
        "  (no arguments: run as a Windows service, started by the SCM)\n");
}

}  // namespace

int wmain(int argc, wchar_t** argv) {
    const std::wstring arg = argc > 1 ? argv[1] : L"";
    if (arg == L"--install")
        return installService();
    if (arg == L"--uninstall")
        return uninstallService();
    if (arg == L"--console") {
        std::string stateDir;
        for (int i = 2; i + 1 < argc; ++i) {
            if (std::wstring(argv[i]) == L"--state-dir") {
                stateDir = wideToUtf8(argv[i + 1]);
                ++i;
            }
        }
        return runConsole(stateDir);
    }
    if (arg == L"--help" || arg == L"-h" || arg == L"/?") {
        printUsage();
        return 0;
    }

    SERVICE_TABLE_ENTRYW table[] = {{const_cast<LPWSTR>(kServiceName), serviceMain}, {nullptr, nullptr}};
    if (!StartServiceCtrlDispatcherW(table)) {
        if (GetLastError() == ERROR_FAILED_SERVICE_CONTROLLER_CONNECT) {
            printUsage();
            return 2;
        }
        return 1;
    }
    return 0;
}
