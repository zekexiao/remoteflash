#pragma once

// Shared kernel for remoteflash_forwarder: libuv socket glue, a record-framed
// TCP stream helper, endpoint utilities and fire-and-forget sending. The
// discovery master is the .NET service in relay/master/. The forwarder is a single
// event-loop program.
//
// v3: the forwarder listens on UDP AND TCP at its default port. TCP traffic is
// record-framed (u16 length, remoteflash/record_framing.h) for both the TFR3
// control messages and the session records it passes through.

#include <uv.h>

#include <array>
#include <cstdint>
#include <optional>
#include <string>
#include <vector>

#include <remoteflash/record_framing.h>
#include <remoteflash/relay_protocol.h>

namespace relayd {

using Token = std::array<uint8_t, remoteflash::relay::kTokenSize>;
std::string endpointText(const sockaddr_in& address);

// Fire-and-forget send: try_send does not queue, so a congested kernel buffer
// drops instead of adding server-side latency. A dropped packet is
// indistinguishable from ordinary network loss, which the remoteflash protocol
// already recovers from.
bool sendTo(uv_udp_t& socket, const uint8_t* data, size_t size, const sockaddr* dest);

// Backing store lives in the receive callback's frame; large enough for any
// remoteflash datagram (1200 bytes) plus control messages.
void onAlloc(uv_handle_t*, size_t suggested, uv_buf_t* buf);

// Bind an IPv4 UDP socket on 0.0.0.0:port with enlarged buffers (video bursts
// are highly concentrated in time; default socket buffers drop them even on
// loopback) and start receiving. Returns false on bind failure.
bool startSocket(uv_udp_t& socket, uint16_t port, uv_udp_recv_cb cb);

// Resolve host[:port] into a sockaddr_in (IPv4 only, matching the protocol).
bool resolveEndpoint(const char* spec, uint16_t defaultPort, sockaddr_in* out);

// Cryptographically secure random bytes via libuv (BCrypt/uv_random).
bool randomBytes(uint8_t* out, size_t size);

// Registration authentication. The shared secret is a deployment credential
// for forwarder operators, not a per-session key: hellos carry a unix
// timestamp and an HMAC-SHA256 over the whole hello body, so a leaked secret
// is the only way in and replays expire after five minutes.
void signForwarderHello(uint8_t* msg, const std::string& secret);
// Signs the extension written by writeForwarderHelloExt after
// signForwarderHello filled the base HMAC; `size` is the total hello size.
void signForwarderHelloExt(uint8_t* msg, size_t size, const std::string& secret);

// ---------------------------------------------------------------------------
// Record-framed TCP stream
// ---------------------------------------------------------------------------

// One accepted or dialed-out TCP connection. Heap-allocated; the wrapper owns
// the uv handle and the frame decoder, delivers complete records to
// onRecord (never across threads), and enforces write-side backpressure so a
// slow reader cannot make the server grow queues without bound. When the
// peer closes or frames violate the grammar the stream shuts down and
// onClosed fires exactly once; the object is deleted right after, so owners
// must drop their references inside onClosed.
struct TcpStream {
    uv_tcp_t handle{};
    remoteflash::RecordFrameDecoder decoder;
    size_t inflightBytes = 0;  // framed writes queued in user space + kernel
    TcpStream* peer = nullptr;  // paired stream, also the upstream reader for backpressure
    std::optional<Token> token;
    bool readPaused = false;
    bool closing = false;
    bool metered = false;
    bool quotaPaused = false;
    uint64_t completedWriteBytes = 0;

    void (*onRecord)(TcpStream&, const uint8_t*, size_t) = nullptr;
    void (*onClosed)(TcpStream&) = nullptr;
    void (*onConnected)(TcpStream&) = nullptr;  // set only while connecting
};

// Backpressure watermarks per direction. Session records are at most 1200
// bytes; 1 MB in flight is a deep pipe that a momentarily slow reader can
// drain without the relay ever dropping (TCP must not drop records).
inline constexpr size_t kTcpHighWater = 1024 * 1024;
inline constexpr size_t kTcpLowWater = 256 * 1024;

struct TcpListener {
    uv_tcp_t handle{};
    void (*onIncoming)(TcpStream&) = nullptr;
};

bool startTcpListener(TcpListener& server, uint16_t port, void (*onIncoming)(TcpStream&));

// An outbound stream calls onConnected once on success. Failures fire onClosed.
TcpStream* connectTcp(const sockaddr_in& dest);

// Batch only complete records from one read. The write owns the buffer until completion.
void appendRecord(std::vector<uint8_t>& batch, const uint8_t* data, size_t size);
void tcpQuotaPause(TcpStream& stream, bool pause);
void tcpWrite(TcpStream& stream, std::vector<uint8_t> batch);
void tcpSend(TcpStream& stream, const uint8_t* data, size_t size);

// Begins shutdown; onClosed fires once, then the object is deleted.
void tcpClose(TcpStream& stream);

}  // namespace relayd
