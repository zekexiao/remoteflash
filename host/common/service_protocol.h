#pragma once

#include <algorithm>
#include <charconv>
#include <cstdint>
#include <cstdlib>
#include <sstream>
#include <string>
#include <string_view>
#include <type_traits>
#include <vector>

// Contract between remoteflash_service.exe (SYSTEM) and the control center.
// Deliberately plain C++ with no UI toolkit and no Windows headers so the
// service, the Avalonia control center and the portable host can share it.
//
// Transport: one byte-mode named-pipe connection per control center instance.
// Both directions are line based UTF-8 ending in '\n'.
//
// The portable control center (no service installed) speaks this same protocol
// to an in-process broker that owns a child host process, so this header is the
// single host-control contract for both modes.
//
// client -> service:
//   start port=47800 fps=0 bitrate=0 codec=auto chroma=auto monitor=0 adaptive=1
//         relay=host:port forceRelay=0 tempmode=0
//   (fps=0 / bitrate=0 / codec=auto / chroma=auto mean "no host override": the
//    host derives its ceiling from the display and encoder, and each client
//    sends what it actually wants over SessionConfig.)
//   stop
//   rotate
//   disconnect <sessionId>
//   permission <sessionId> <control|clipboard|upload|browse|modify|display> <on|off>
//   permanent <password>          (bare "permanent" clears it)
//   tempmode after-use|daily
//   account-pubkey                 (replies with the host ed25519 public key)
//   account-init-identity          (creates the identity if absent, then replies with the public key)
//   account-status                 (replies with account.id/account.cert/account.refresh)
//   account-cert <base64> <id> <refresh>
//                                   (writes account.cert/account.id/account.refresh;
//                                    the refresh token stays on the host, not in
//                                    the control center's settings)
//   account-clear                  (removes the account enrollment)
//   restart                        (stops and relaunches the host)
//
// service -> client:
//   every host stdout line verbatim (ordinary log lines and @event lines), plus
//   @event service starting|running|waiting-session|stopped|
//           exited <code> retrying|failed <reason>|error <text>|
//           account-pubkey <base64>|
//           account-status <id|-> <certExpiry|0> <refresh|->|
//           account-cert ok|account-clear ok
//
// `exited <code> retrying` is the only event that promises an automatic host
// restart. The service sends it only when sharing is still requested, a control
// center on the active console session is connected and the relaunch has been
// scheduled with the service's own backoff; the exit code stays in the service
// log. It is addressed to the clients of that console session, so a control
// center from another session must not treat it as its own restart. When no
// relaunch is scheduled the service sends `stopped` instead, and a control
// center must show the host as not running. A bare `exited <code>` from an
// older service carries no such promise and must be shown as a plain exit.
//
// Host stdout has one internal line that the service consumes instead of
// forwarding: `@service sas` asks the service process to raise the Secure
// Attention Sequence (Ctrl+Alt+Del) for the console session. Only a host
// launched with `--service-sas` sends it.
//
// A start that would launch the host is refused for a non-elevated sender
// (`error elevation-required`); the control center answers with a UAC helper.
// The permanent password is accepted only over this pipe; the service stores a
// machine-DPAPI-protected copy and hands it to the host on stdin, so it never
// appears on a command line.
namespace remoteflash::service {

template <typename HandleLine>
void consumeLines(std::string& pending, std::string_view bytes, HandleLine handleLine) {
    pending.append(bytes);
    size_t start = 0;
    for (size_t end; (end = pending.find('\n', start)) != std::string::npos; start = end + 1)
        handleLine(pending.substr(start, end - start));
    pending.erase(0, start);
}

inline constexpr std::uint32_t kInvalidConsoleSession = 0xFFFFFFFFu;

inline bool consoleSessionValid(std::uint32_t session) {
    return session != kInvalidConsoleSession;
}

// Per-session local host switches. These are host-local UI groups, not the
// remote Allow bits; each maps to an allow group where the host intersects it
// with capabilities, the client's request and enterprise policy.
inline constexpr std::uint32_t kPermissionControl = 1u << 0;
inline constexpr std::uint32_t kPermissionClipboard = 1u << 1;
inline constexpr std::uint32_t kPermissionUpload = 1u << 2;
inline constexpr std::uint32_t kPermissionBrowse = 1u << 3;
inline constexpr std::uint32_t kPermissionModify = 1u << 4;
inline constexpr std::uint32_t kPermissionDisplay = 1u << 5;
inline constexpr std::uint32_t kPermissionAll = 0x3Fu;

struct HostPermissionCommand {
    std::uint64_t sessionId = 0;
    std::uint32_t group = 0;  // one kPermission* bit
    bool enabled = false;
};

inline bool validPermissionGroup(std::uint32_t group) {
    return group != 0 && (group & (group - 1)) == 0 && (group & ~kPermissionAll) == 0;
}

inline std::string_view permissionGroupName(std::uint32_t group) {
    switch (group) {
    case kPermissionControl: return "control";
    case kPermissionClipboard: return "clipboard";
    case kPermissionUpload: return "upload";
    case kPermissionBrowse: return "browse";
    case kPermissionModify: return "modify";
    case kPermissionDisplay: return "display";
    default: return {};
    }
}

inline std::uint32_t permissionGroupFromName(std::string_view name) {
    if (name == "control")
        return kPermissionControl;
    if (name == "clipboard")
        return kPermissionClipboard;
    if (name == "upload")
        return kPermissionUpload;
    if (name == "browse")
        return kPermissionBrowse;
    if (name == "modify")
        return kPermissionModify;
    if (name == "display")
        return kPermissionDisplay;
    return 0;
}

inline bool parsePermissionCommand(std::string_view line, HostPermissionCommand& out);
inline std::string serializePermissionCommand(const HostPermissionCommand& command);

// Session-control commands originate from a control center on the active
// console session, matching the pipe admission rule.
inline bool sessionCommandAuthorized(std::uint32_t senderSession, std::uint32_t consoleSession) {
    return consoleSessionValid(consoleSession) && senderSession == consoleSession;
}

struct HostExitDecision {
    bool retryScheduled = false;
    bool wanted = false;
    bool consoleSessionValid = false;
    bool consoleUnchanged = false;
    bool hasClientInSession = false;
};

// A restart may be announced only when the service has actually scheduled one
// and a control center on the still-active console session can own it.
inline bool hostExitPromisesRestart(const HostExitDecision& decision) {
    return decision.retryScheduled && decision.wanted && decision.consoleSessionValid && decision.consoleUnchanged &&
           decision.hasClientInSession;
}

// Value after "@event service ". A bare "exited <code>" is not emitted by this
// contract: either the service confirms the relaunch or the host is stopped.
inline std::string hostExitEvent(bool retrying, std::uint32_t exitCode) {
    return retrying ? "exited " + std::to_string(exitCode) + " retrying" : "stopped";
}

inline constexpr wchar_t kServiceName[] = L"remoteflash";
inline constexpr wchar_t kServiceDisplayName[] = L"remoteflash Host Service";
inline constexpr const char* kPipeName = "remoteflash-service";
inline constexpr wchar_t kPipePath[] = L"\\\\.\\pipe\\remoteflash-service";
inline constexpr const char* kDefaultStateDir = "C:\\ProgramData\\remoteflash";

struct HostConfig {
    bool wanted = false;
    int port = 47800;
    int fps = 0;  // 0 = follow the display refresh; a positive value is a developer/policy cap
    int bitrateMbps = 0;  // 0 = no fixed host ceiling; clients choose their own
    std::string codec = "auto";   // auto, h264, hevc, av1 or vp9
    std::string chroma = "auto";  // auto, 420, 444 or gray
    int monitor = 0;
    bool adaptive = true;
    std::string relay;
    std::string relayKey;
    std::string serverMode = "direct-ip";
    std::string issuerKey;
    std::string deploymentId;
    bool forceRelay = false;
    int tempPasswordMode = 0;  // 0 after-use, 1 daily

    bool sameHostArgs(const HostConfig& o) const {
        return port == o.port && fps == o.fps && bitrateMbps == o.bitrateMbps && codec == o.codec &&
               chroma == o.chroma && monitor == o.monitor && adaptive == o.adaptive && relay == o.relay &&
               relayKey == o.relayKey && serverMode == o.serverMode && issuerKey == o.issuerKey &&
               deploymentId == o.deploymentId && forceRelay == o.forceRelay && tempPasswordMode == o.tempPasswordMode;
    }
};

inline bool validHostRates(int fps, int bitrateMbps) {
    return fps >= 0 && fps <= 1000 && bitrateMbps >= 0 && bitrateMbps <= 1000;
}

inline bool validCodec(std::string_view value) {
    return value == "auto" || value == "hevc" || value == "h264" || value == "av1" || value == "vp9";
}

inline bool validChroma(std::string_view value) {
    return value == "auto" || value == "420" || value == "444" || value == "gray";
}

inline bool validServerMode(const HostConfig& c, bool checkCredential = true) {
    if (c.serverMode != "enterprise" && !c.deploymentId.empty())
        return false;
    if (c.serverMode == "direct-ip")
        return c.relay.empty() && c.relayKey.empty() && c.issuerKey.empty() && !c.forceRelay;
    if (c.serverMode == "forward")
        return !c.relay.empty() && (!checkCredential || !c.relayKey.empty()) && c.issuerKey.empty();
    if (c.serverMode != "enterprise" || c.relay.empty() || !c.relayKey.empty() || c.issuerKey.size() != 64)
        return false;
    if (c.deploymentId.empty() || c.deploymentId.size() > 128 || !std::ranges::all_of(c.deploymentId, [](char ch) {
            return (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'z') || (ch >= 'A' && ch <= 'Z') || ch == '.' ||
                   ch == '-';
        }))
        return false;
    return std::ranges::all_of(c.issuerKey, [](char ch) {
        return (ch >= '0' && ch <= '9') || (ch >= 'a' && ch <= 'f') || (ch >= 'A' && ch <= 'F');
    });
}

inline bool validHostConfig(const HostConfig& c, bool checkCredential = true) {
    return c.port > 0 && c.port <= 65535 && validHostRates(c.fps, c.bitrateMbps) && c.monitor >= 0 &&
           validCodec(c.codec) && validChroma(c.chroma) && c.tempPasswordMode >= 0 && c.tempPasswordMode <= 1 &&
           (!c.forceRelay || !c.relay.empty()) && validServerMode(c, checkCredential);
}

enum class ConfigFormat { Start, Ini };

template <typename Config, typename Visit>
void visitConfigFields(Config& c, ConfigFormat format, Visit visit) {
    visit("port", c.port);
    visit("fps", c.fps);
    visit("bitrate", c.bitrateMbps);
    visit("codec", c.codec);
    visit("chroma", c.chroma);
    visit("monitor", c.monitor);
    visit("adaptive", c.adaptive);
    visit("relay", c.relay);
    visit("serverMode", c.serverMode);
    visit("issuerKey", c.issuerKey);
    visit("deploymentId", c.deploymentId);
    if (format == ConfigFormat::Start)
        visit("relayKey", c.relayKey);
    visit("forceRelay", c.forceRelay);
    visit("tempmode", c.tempPasswordMode);
}

inline bool readConfigField(HostConfig& c, std::string_view key, const std::string& value, ConfigFormat format) {
    bool found = false;
    visitConfigFields(c, format, [&](std::string_view name, auto& field) {
        if (name != key)
            return;
        using T = std::remove_reference_t<decltype(field)>;
        if constexpr (std::is_same_v<T, bool>)
            field = key == "forceRelay" && format == ConfigFormat::Ini ? value == "1" : value != "0";
        else if constexpr (std::is_same_v<T, int>)
            field = std::atoi(value.c_str());
        else
            field = value;
        found = true;
    });
    return found;
}

inline void writeConfigFields(std::ostream& out, const HostConfig& c, ConfigFormat format) {
    visitConfigFields(c, format, [&](std::string_view name, const auto& field) {
        if (format == ConfigFormat::Start)
            out << ' ';
        out << name << '=';
        if constexpr (std::is_same_v<std::decay_t<decltype(field)>, bool>)
            out << (field ? 1 : 0);
        else
            out << field;
        if (format == ConfigFormat::Ini)
            out << '\n';
    });
}

inline std::string serializeStart(const HostConfig& c) {
    std::ostringstream out;
    out << "start";
    writeConfigFields(out, c, ConfigFormat::Start);
    return out.str();
}

// Command-line arguments for remoteflash_host.exe. Both launch paths use this
// function - the service builds its CreateProcess command line from it and the
// portable broker builds its QProcess argument list - so the two modes cannot
// drift apart. stateDir is only set for the SYSTEM host (service mode).
template <typename Config, typename Visit>
void visitHostArgs(Config& c, Visit visit) {
    visit("--port", c.port, true);
    visit("--fps", c.fps, c.fps > 0);
    visit("--bitrate", c.bitrateMbps, c.bitrateMbps > 0);
    visit("--codec", c.codec, c.codec != "auto");
    visit("--chroma", c.chroma, c.chroma != "auto");
    visit("--monitor", c.monitor, true);
    visit("--no-adaptive", c.adaptive, !c.adaptive);
    visit("--relay", c.relay, !c.relay.empty());
    visit("--relay-key", c.relayKey, !c.relayKey.empty());
    visit("--server-mode", c.serverMode, c.serverMode != "direct-ip");
    visit("--issuer-key", c.issuerKey, !c.issuerKey.empty());
    visit("--deployment-id", c.deploymentId, !c.deploymentId.empty());
    visit("--force-relay", c.forceRelay, c.forceRelay);
}

inline constexpr char kTempPasswordArg[] = "--temp-password-mode";
inline constexpr char kStateDirArg[] = "--state-dir";

inline std::vector<std::string> hostArgs(const HostConfig& c, const std::string& stateDir = {}) {
    std::vector<std::string> args;
    visitHostArgs(c, [&](const char* key, const auto& field, bool emit) {
        if (!emit)
            return;
        args.emplace_back(key);
        using T = std::decay_t<decltype(field)>;
        if constexpr (std::is_same_v<T, int>)
            args.push_back(std::to_string(field));
        else if constexpr (std::is_same_v<T, std::string>)
            args.push_back(field);
    });
    args.insert(args.end(), {kTempPasswordArg, c.tempPasswordMode ? "daily" : "after-use"});
    if (!stateDir.empty())
        args.insert(args.end(), {kStateDirArg, stateDir});
    return args;
}

template <typename Validate>
bool readHostArg(HostConfig& c, int argc, char** argv, int& index, Validate validate) {
    const std::string_view arg = argv[index];
    bool found = false;
    visitHostArgs(c, [&](std::string_view key, auto& field, bool) {
        if (key != arg)
            return;
        using T = std::remove_reference_t<decltype(field)>;
        if constexpr (std::is_same_v<T, bool>) {
            field = key == "--force-relay";
        } else {
            if (index + 1 >= argc)
                return;
            const char* value = argv[index + 1];
            if constexpr (std::is_same_v<T, int>) {
                field = std::atoi(value);
            } else {
                if (!validate(key, std::string_view{value}))
                    return;
                field = value;
            }
            ++index;
        }
        found = true;
    });
    return found;
}

inline std::vector<std::string> splitTokens(const std::string& line) {
    std::vector<std::string> tokens;
    size_t start = 0;
    while (start <= line.size()) {
        const size_t space = line.find(' ', start);
        if (space == std::string::npos) {
            tokens.push_back(line.substr(start));
            break;
        }
        tokens.push_back(line.substr(start, space - start));
        start = space + 1;
    }
    return tokens;
}

inline bool parsePermissionCommand(std::string_view line, HostPermissionCommand& out) {
    if (line.rfind("permission ", 0) != 0)
        return false;
    const std::vector<std::string> tokens = splitTokens(std::string(line));
    if (tokens.size() != 4 || tokens[0] != "permission")
        return false;
    std::uint64_t id = 0;
    const char* first = tokens[1].data();
    const char* last = first + tokens[1].size();
    const auto [ptr, error] = std::from_chars(first, last, id);
    if (error != std::errc{} || ptr != last || id == 0)
        return false;
    const std::uint32_t group = permissionGroupFromName(tokens[2]);
    if (!validPermissionGroup(group))
        return false;
    if (tokens[3] != "on" && tokens[3] != "off")
        return false;
    out = {id, group, tokens[3] == "on"};
    return true;
}

inline std::string serializePermissionCommand(const HostPermissionCommand& command) {
    if (command.sessionId == 0 || !validPermissionGroup(command.group))
        return {};
    return "permission " + std::to_string(command.sessionId) + " " + std::string(permissionGroupName(command.group)) +
           (command.enabled ? " on" : " off");
}

// Parses a start command; unknown or malformed assignments reject the whole
// command (a typo must not silently start the host with defaults).
inline bool parseStart(const std::string& line, HostConfig& out) {
    const std::vector<std::string> tokens = splitTokens(line);
    if (tokens.empty() || tokens[0] != "start")
        return false;
    HostConfig c;
    c.wanted = true;
    int seen = 0;
    for (size_t i = 1; i < tokens.size(); ++i) {
        const std::string& token = tokens[i];
        const size_t eq = token.find('=');
        if (eq == std::string::npos)
            return false;
        const std::string key = token.substr(0, eq);
        const std::string value = token.substr(eq + 1);
        if (!readConfigField(c, key, value, ConfigFormat::Start))
            return false;
        ++seen;
    }
    if (seen == 0 || !validHostConfig(c))
        return false;
    out = c;
    return true;
}

}  // namespace remoteflash::service
