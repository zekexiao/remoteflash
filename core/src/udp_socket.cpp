#include "remoteflash/udp_socket.h"
#include "remoteflash/os.h"

#ifdef RF_OS_WINDOWS
#include <winsock2.h>
#include <ws2tcpip.h>
#include <mswsock.h>
using socklen_type = int;
#else
#include <arpa/inet.h>
#include <netdb.h>
#include <netinet/in.h>
#include <poll.h>
#include <sys/socket.h>
#include <sys/time.h>
#include <unistd.h>
using socklen_type = socklen_t;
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

sockaddr_in toSockaddr(const Endpoint& e) {
    sockaddr_in a{};
    a.sin_family = AF_INET;
    a.sin_addr.s_addr = e.ip;
    a.sin_port = htons(e.port);
    return a;
}

}  // namespace

UdpSocket::~UdpSocket() {
    close();
}

bool UdpSocket::open(uint16_t bindPort, int bufferBytes) {
    ensureNetInit();
    close();
    const auto s = ::socket(AF_INET, SOCK_DGRAM, IPPROTO_UDP);
#ifdef RF_OS_WINDOWS
    if (s == INVALID_SOCKET)
        return false;
    // Without this, an ICMP port-unreachable for a previous send makes
    // recvfrom fail with WSAECONNRESET.
    BOOL off = FALSE;
    DWORD ret = 0;
    WSAIoctl(s, SIO_UDP_CONNRESET, &off, sizeof(off), nullptr, 0, &ret, nullptr, nullptr);
#else
    if (s < 0)
        return false;
#endif
    fd_ = static_cast<intptr_t>(s);
    setsockopt(s, SOL_SOCKET, SO_RCVBUF, reinterpret_cast<const char*>(&bufferBytes), sizeof(bufferBytes));
    setsockopt(s, SOL_SOCKET, SO_SNDBUF, reinterpret_cast<const char*>(&bufferBytes), sizeof(bufferBytes));

    sockaddr_in a{};
    a.sin_family = AF_INET;
    a.sin_addr.s_addr = htonl(INADDR_ANY);
    a.sin_port = htons(bindPort);
    if (::bind(s, reinterpret_cast<sockaddr*>(&a), sizeof(a)) != 0) {
        close();
        return false;
    }
    return true;
}

void UdpSocket::close() {
    if (fd_ < 0)
        return;
#ifdef RF_OS_WINDOWS
    closesocket(static_cast<SOCKET>(fd_));
#else
    ::close(static_cast<int>(fd_));
#endif
    fd_ = -1;
}

bool UdpSocket::sendTo(const Endpoint& to, std::span<const uint8_t> data) {
    const sockaddr_in a = toSockaddr(to);
    const auto n = ::sendto(static_cast<decltype(::socket(0, 0, 0))>(fd_), reinterpret_cast<const char*>(data.data()),
                            static_cast<int>(data.size()), 0, reinterpret_cast<const sockaddr*>(&a), sizeof(a));
    return n == static_cast<decltype(n)>(data.size());
}

int UdpSocket::recvFrom(Endpoint& from, std::span<uint8_t> buf, int timeoutMs) {
    const auto s = static_cast<decltype(::socket(0, 0, 0))>(fd_);
    // Wait with poll rather than SO_RCVTIMEO: on Windows a receive that times
    // out can swallow a datagram that arrives at that very moment.
    pollfd pfd{};
    pfd.fd = s;
    pfd.events = POLLIN;
#ifdef RF_OS_WINDOWS
    if (WSAPoll(&pfd, 1, timeoutMs) <= 0)
        return -1;
#else
    if (poll(&pfd, 1, timeoutMs) <= 0)
        return -1;
#endif
    sockaddr_in a{};
    socklen_type len = sizeof(a);
    const auto n = ::recvfrom(s, reinterpret_cast<char*>(buf.data()), static_cast<int>(buf.size()), 0,
                              reinterpret_cast<sockaddr*>(&a), &len);
    if (n < 0)
        return -1;
    from.ip = a.sin_addr.s_addr;
    from.port = ntohs(a.sin_port);
    return static_cast<int>(n);
}

}  // namespace remoteflash
