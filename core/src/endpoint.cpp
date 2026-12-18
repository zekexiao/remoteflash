#include "remoteflash/endpoint.h"
#include "remoteflash/os.h"

#ifdef RF_OS_WINDOWS
#include <winsock2.h>
#include <ws2tcpip.h>
#else
#include <arpa/inet.h>
#include <netdb.h>
#include <netinet/in.h>
#include <sys/socket.h>
#include <unistd.h>
#endif

namespace remoteflash {

namespace {

void ensureNetInit() {
#ifdef RF_OS_WINDOWS
    static const bool once = [] {
        WSADATA d;
        return WSAStartup(MAKEWORD(2, 2), &d) == 0;
    }();
    (void)once;
#endif
}

}  // namespace

std::string Endpoint::ipString() const {
    if (ip == 0)
        return {};
    char buf[INET_ADDRSTRLEN] = {};
    in_addr a{};
    a.s_addr = ip;
    if (!inet_ntop(AF_INET, &a, buf, sizeof(buf)))
        return {};
    return buf;
}

std::string Endpoint::toString() const {
    char buf[INET_ADDRSTRLEN] = {};
    in_addr a{};
    a.s_addr = ip;
    inet_ntop(AF_INET, &a, buf, sizeof(buf));
    return std::string(buf) + ":" + std::to_string(port);
}

std::string Endpoint::localIpFor(const Endpoint& peer) {
    ensureNetInit();
    auto probe = [](uint32_t targetIp, uint16_t targetPort) -> std::string {
#ifdef RF_OS_WINDOWS
        const SOCKET fd = ::socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
        if (fd == INVALID_SOCKET)
            return {};
#else
        const int fd = ::socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
        if (fd < 0)
            return {};
#endif
        sockaddr_in dst{};
        dst.sin_family = AF_INET;
        dst.sin_addr.s_addr = targetIp;
        dst.sin_port = htons(targetPort ? targetPort : 53);

        std::string result;
        if (::connect(fd, reinterpret_cast<const sockaddr*>(&dst), sizeof(dst)) == 0) {
            sockaddr_in local{};
#ifdef RF_OS_WINDOWS
            int len = sizeof(local);
#else
            socklen_t len = sizeof(local);
#endif
            if (::getsockname(fd, reinterpret_cast<sockaddr*>(&local), &len) == 0 && local.sin_addr.s_addr != 0) {
                char buf[INET_ADDRSTRLEN] = {};
                if (inet_ntop(AF_INET, &local.sin_addr, buf, sizeof(buf)))
                    result = buf;
            }
        }
#ifdef RF_OS_WINDOWS
        ::closesocket(fd);
#else
        ::close(fd);
#endif
        return result;
    };

    if (peer.ip != 0) {
        if (auto ip = probe(peer.ip, peer.port); !ip.empty())
            return ip;
    }
    in_addr fallback{};
    inet_pton(AF_INET, "8.8.8.8", &fallback);
    if (auto ip = probe(fallback.s_addr, 53); !ip.empty())
        return ip;
    return "127.0.0.1";
}

std::optional<Endpoint> Endpoint::resolve(const std::string& host, uint16_t port) {
    ensureNetInit();
    addrinfo hints{};
    hints.ai_family = AF_INET;
    hints.ai_socktype = SOCK_DGRAM;
    addrinfo* res = nullptr;
    if (getaddrinfo(host.c_str(), nullptr, &hints, &res) != 0 || !res)
        return std::nullopt;
    Endpoint e{reinterpret_cast<sockaddr_in*>(res->ai_addr)->sin_addr.s_addr, port};
    freeaddrinfo(res);
    return e;
}

}  // namespace remoteflash
