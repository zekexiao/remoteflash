#include "common.h"

#include <remoteflash/relay_auth.h>

#include <sodium.h>

#include <array>
#include <cstdlib>
#include <utility>
#include <cstring>
#include <vector>

namespace relayd {

namespace {

struct TcpWriteReq {
    uv_write_t req;
    std::vector<uint8_t> framed;
};

void onTcpRead(uv_stream_t*, ssize_t, const uv_buf_t*);

void tcpMaybePause(TcpStream& s) {
    if (s.inflightBytes > kTcpHighWater && s.peer && !s.peer->readPaused && !s.peer->closing) {
        s.peer->readPaused = true;
        uv_read_stop(reinterpret_cast<uv_stream_t*>(&s.peer->handle));
    }
}

void onTcpAlloc(uv_handle_t*, size_t, uv_buf_t* buf) {
    static thread_local std::vector<uint8_t> storage(64 * 1024);
    buf->base = reinterpret_cast<char*>(storage.data());
    buf->len = static_cast<unsigned>(storage.size());
}

// Stream-owned write accounting: pause the upstream reader once our backlog
// grows, resume it once the drain gets comfortably below the low mark.
void tcpResumeSourceIfNeeded(TcpStream& s) {
    if (s.peer && s.peer->readPaused && !s.peer->quotaPaused && s.inflightBytes < kTcpLowWater && !s.peer->closing) {
        s.peer->readPaused = false;
        uv_read_start(reinterpret_cast<uv_stream_t*>(&s.peer->handle), onTcpAlloc, onTcpRead);
    }
}

void onTcpWriteDone(uv_write_t* req, int status) {
    auto* wr = static_cast<TcpWriteReq*>(req->data);
    auto& s = *static_cast<TcpStream*>(req->handle->data);
    s.inflightBytes -= wr->framed.size();
    if (status == 0)
        s.completedWriteBytes += wr->framed.size();
    delete wr;
    if (status != 0) {
        tcpClose(s);
        return;
    }
    tcpResumeSourceIfNeeded(s);
}

void onTcpRead(uv_stream_t* stream, ssize_t nread, const uv_buf_t* buf) {
    auto& s = *static_cast<TcpStream*>(stream->data);
    if (s.closing)
        return;
    if (nread < 0) {
        tcpClose(s);  // EOF or error: a truncated partial record dies with the connection
        return;
    }
    if (nread == 0)
        return;  // EAGAIN/EWOULDBLOCK: the stream is healthy, just empty
    const auto* data = reinterpret_cast<const uint8_t*>(buf->base);
    // A Bind and the first paired records may arrive in the same read.
    // Consult peer after each decoded record and never forward partial frames.
    std::vector<uint8_t> batch;
    const auto capacity = s.decoder.pendingBytes() + static_cast<size_t>(nread);
    const bool ok = s.decoder.feed(data, static_cast<size_t>(nread), [&](const uint8_t* rec, size_t n) {
        if (s.closing)
            return;
        if (s.peer && !s.metered) {
            if (batch.empty())
                batch.reserve(capacity);
            appendRecord(batch, rec, n);
        } else if (s.onRecord) {
            s.onRecord(s, rec, n);
        }
    });
    if (!batch.empty())
        tcpWrite(*s.peer, std::move(batch));
    if (!ok && !s.closing)
        tcpClose(s);  // framing violation is fatal
}

void onTcpHandleClosed(uv_handle_t* handle) {
    auto& s = *static_cast<TcpStream*>(handle->data);
    if (s.onClosed)
        s.onClosed(s);
    delete &s;
}

void onUnconnectedHandleClosed(uv_handle_t* handle) {
    delete static_cast<TcpStream*>(handle->data);
}

void onIncomingConnection(uv_stream_t* server, int status) {
    if (status != 0)
        return;  // transient accept failure: keep listening
    auto* stream = new TcpStream();
    uv_tcp_init(server->loop, &stream->handle);
    if (uv_accept(server, reinterpret_cast<uv_stream_t*>(&stream->handle)) != 0) {
        stream->handle.data = stream;
        uv_close(reinterpret_cast<uv_handle_t*>(&stream->handle), onUnconnectedHandleClosed);
        return;
    }
    stream->handle.data = stream;
    uv_read_start(reinterpret_cast<uv_stream_t*>(&stream->handle), onTcpAlloc, onTcpRead);
    static_cast<TcpListener*>(server->data)->onIncoming(*stream);
}

void onOutboundConnect(uv_connect_t* req, int status) {
    auto& s = *static_cast<TcpStream*>(req->data);
    delete req;
    if (s.closing)
        return;
    if (status != 0) {
        tcpClose(s);
        return;
    }
    if (auto connected = std::exchange(s.onConnected, nullptr))
        connected(s);
    if (!s.closing)
        uv_read_start(reinterpret_cast<uv_stream_t*>(&s.handle), onTcpAlloc, onTcpRead);
}

}  // namespace

bool startTcpListener(TcpListener& server, uint16_t port, void (*onIncoming)(TcpStream&)) {
    sockaddr_in addr{};
    uv_ip4_addr("0.0.0.0", port, &addr);
    if (uv_tcp_init(uv_default_loop(), &server.handle) != 0 ||
        uv_tcp_bind(&server.handle, reinterpret_cast<const sockaddr*>(&addr), 0) != 0)
        return false;
    server.handle.data = &server;
    server.onIncoming = onIncoming;
    return uv_listen(reinterpret_cast<uv_stream_t*>(&server.handle), 128, onIncomingConnection) == 0;
}

TcpStream* connectTcp(const sockaddr_in& dest) {
    auto* stream = new TcpStream();
    uv_tcp_init(uv_default_loop(), &stream->handle);
    stream->handle.data = stream;
    auto* req = new uv_connect_t();
    req->data = stream;
    if (uv_tcp_connect(req, &stream->handle, reinterpret_cast<const sockaddr*>(&dest), onOutboundConnect) != 0) {
        delete req;
        uv_close(reinterpret_cast<uv_handle_t*>(&stream->handle), onUnconnectedHandleClosed);
        return nullptr;
    }
    return stream;
}

void tcpQuotaPause(TcpStream& stream, bool pause) {
    if (stream.quotaPaused == pause || stream.closing)
        return;
    stream.quotaPaused = pause;
    if (pause && !stream.readPaused) {
        stream.readPaused = true;
        uv_read_stop(reinterpret_cast<uv_stream_t*>(&stream.handle));
    } else if (!pause && stream.peer) {
        tcpResumeSourceIfNeeded(*stream.peer);
    }
}

void appendRecord(std::vector<uint8_t>& batch, const uint8_t* data, size_t size) {
    const size_t start = batch.size();
    batch.resize(start + remoteflash::kRecordLenSize + size);
    remoteflash::writeRecordFramed(std::span(batch).subspan(start), {data, size});
}

void tcpWrite(TcpStream& stream, std::vector<uint8_t> batch) {
    if (stream.closing || batch.empty())
        return;
    auto* wr = new TcpWriteReq{{}, std::move(batch)};
    wr->req.data = wr;
    auto buf = uv_buf_init(reinterpret_cast<char*>(wr->framed.data()), static_cast<unsigned>(wr->framed.size()));
    if (uv_write(&wr->req, reinterpret_cast<uv_stream_t*>(&stream.handle), &buf, 1, onTcpWriteDone) != 0) {
        delete wr;
        tcpClose(stream);
        return;
    }
    stream.inflightBytes += wr->framed.size();
    tcpMaybePause(stream);
}

void tcpSend(TcpStream& stream, const uint8_t* data, size_t size) {
    if (stream.closing || !size || size > remoteflash::kMaxRecordSize)
        return;
    std::vector<uint8_t> batch;
    appendRecord(batch, data, size);
    tcpWrite(stream, std::move(batch));
}

void tcpClose(TcpStream& stream) {
    if (stream.closing)
        return;
    stream.closing = true;
    uv_read_stop(reinterpret_cast<uv_stream_t*>(&stream.handle));
    uv_close(reinterpret_cast<uv_handle_t*>(&stream.handle), onTcpHandleClosed);
}

std::string endpointText(const sockaddr_in& address) {
    char buf[INET_ADDRSTRLEN] = {};
    uv_ip4_name(&address, buf, sizeof(buf));
    return std::string(buf) + ":" + std::to_string(ntohs(address.sin_port));
}

bool sendTo(uv_udp_t& socket, const uint8_t* data, size_t size, const sockaddr* dest) {
    uv_buf_t buf = uv_buf_init(reinterpret_cast<char*>(const_cast<uint8_t*>(data)), static_cast<unsigned>(size));
    return uv_udp_try_send(&socket, &buf, 1, dest) == static_cast<int>(size);
}

void onAlloc(uv_handle_t*, size_t suggested, uv_buf_t* buf) {
    static thread_local std::array<char, 2048> storage;
    buf->base = storage.data();
    buf->len = static_cast<unsigned>(storage.size());
    (void)suggested;
}

bool startSocket(uv_udp_t& socket, uint16_t port, uv_udp_recv_cb cb) {
    sockaddr_in addr4{};
    uv_ip4_addr("0.0.0.0", port, &addr4);
    if (uv_udp_bind(&socket, reinterpret_cast<const sockaddr*>(&addr4), 0) != 0)
        return false;
    int bufSize = 8 * 1024 * 1024;
    uv_recv_buffer_size(reinterpret_cast<uv_handle_t*>(&socket), &bufSize);
    uv_send_buffer_size(reinterpret_cast<uv_handle_t*>(&socket), &bufSize);
    return uv_udp_recv_start(&socket, onAlloc, cb) == 0;
}

bool resolveEndpoint(const char* spec, uint16_t defaultPort, sockaddr_in* out) {
    std::string host(spec);
    uint16_t port = defaultPort;
    if (const auto colon = host.rfind(':'); colon != std::string::npos) {
        port = static_cast<uint16_t>(std::atoi(host.c_str() + colon + 1));
        host.resize(colon);
    }
    // getaddrinfo through libuv is async; for a dotted-quad or a one-shot
    // startup resolve, uv_ip4_addr plus a fallback to blocking resolution is
    // enough. Forwarders run on servers with static addresses, so keep it simple.
    if (uv_ip4_addr(host.c_str(), port, out) == 0)
        return true;
    addrinfo hints{};
    hints.ai_family = AF_INET;
    hints.ai_socktype = SOCK_DGRAM;
    addrinfo* res = nullptr;
    if (getaddrinfo(host.c_str(), nullptr, &hints, &res) != 0 || !res)
        return false;
    *out = *reinterpret_cast<sockaddr_in*>(res->ai_addr);
    out->sin_port = htons(port);
    freeaddrinfo(res);
    return true;
}

bool randomBytes(uint8_t* out, size_t size) {
    return uv_random(nullptr, nullptr, out, size, 0, nullptr) == 0;
}

void signForwarderHello(uint8_t* msg, const std::string& secret) {
    const auto ts = remoteflash::relay::authNowSec();
    for (int i = 0; i < 8; ++i)
        msg[remoteflash::relay::kForwarderHelloTsOffset + i] = static_cast<uint8_t>(ts >> (8 * i));
    if (secret.empty())
        return;
    crypto_auth_hmacsha256_state st;
    crypto_auth_hmacsha256_init(&st, reinterpret_cast<const unsigned char*>(secret.data()), secret.size());
    // Everything after the type byte: port, advertise-ip, timestamp.
    crypto_auth_hmacsha256_update(&st, msg + remoteflash::relay::kHeaderSize,
                                  remoteflash::relay::kForwarderHelloHmacOffset - remoteflash::relay::kHeaderSize);
    crypto_auth_hmacsha256_final(&st, msg + remoteflash::relay::kForwarderHelloHmacOffset);
}

void signForwarderHelloExt(uint8_t* msg, size_t size, const std::string& secret) {
    if (secret.empty() || size < remoteflash::relay::kForwarderHelloExtMinSize)
        return;
    crypto_auth_hmacsha256_state st;
    crypto_auth_hmacsha256_init(&st, reinterpret_cast<const unsigned char*>(secret.data()), secret.size());
    crypto_auth_hmacsha256_update(&st, msg + remoteflash::relay::kHeaderSize,
                                  size - 32 - remoteflash::relay::kHeaderSize);
    crypto_auth_hmacsha256_final(&st, msg + size - 32);
}

}  // namespace relayd
