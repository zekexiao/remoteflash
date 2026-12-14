// remoteflash_forwarder: worker data plane or standalone discovery and relay.
//
// Learns pairings purely from the data plane: the first two endpoints that
// present the same 128-bit pairing token via a Bind are paired, and all
// subsequent non-control traffic is forwarded between them verbatim. The
// token is minted by remoteflash_master per pairing and reaches the endpoints
// through it in worker mode. In standalone mode discovery mints tokens here.
// remoteflash session traffic is end-to-end encrypted before it reaches here.
//
// v3 adds the TCP plane: endpoints that cannot use UDP dial two outbound TCP
// connections to us (one per side), present their Bind as the first framed
// record, and every later record is forwarded to the partner with full
// framing fidelity (the forwarder re-emits whole records, it never parses
// payloads). A paired connection set lives and dies together.
//
// Run as many of these as bandwidth requires; the master distributes pairings
// across all live ones, per transport.

#include <remoteflash/relay_protocol.h>
#include <remoteflash/relay_auth.h>

#include <uv.h>

#include <algorithm>
#include <charconv>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <map>
#include <memory>
#include <string>
#include <string_view>
#include <unordered_map>
#include <vector>

#include "common.h"
#include "relay_credit.h"
#include "standalone_rendezvous.h"

namespace {

using Clock = std::chrono::steady_clock;
using relayd::endpointText;
using relayd::TcpStream;
using relayd::Token;
using Rendezvous = relayd::StandaloneRendezvous;
namespace wire = remoteflash::relay;

constexpr auto kBindingIdleTtl = std::chrono::seconds(90);
// A pairing slot whose owner has been silent this long may be taken over by a
// new endpoint presenting the same token. Live endpoints rebind every 1-2 s,
// so this only fires when a NAT remapping moved the endpoint - without it the
// relayed path stayed dead until the 90 s idle expiry.
constexpr auto kSlotReplaceAfterSilence = std::chrono::seconds(15);
constexpr auto kTcpPairWaitTtl = std::chrono::seconds(30);
// Backlog of one-side-early records in a TCP slot waiting for its partner.
constexpr size_t kTcpBacklogRecords = 512;
constexpr size_t kTcpBacklogBytes = 1024 * 1024;
constexpr size_t kMaxBindings = 8192;
// Rate limit on new bindings per source IP: presenting random tokens is the
// one way to fill the binding table, so cap how fast one address may create.
constexpr int kMaxNewBindingsPerWindow = 20;
constexpr auto kNewBindingWindow = std::chrono::seconds(10);

uint64_t endpointKey(const sockaddr_in& address) {
    return (static_cast<uint64_t>(address.sin_addr.s_addr) << 16) | address.sin_port;
}

struct Slot {
    sockaddr_in address{};
    Clock::time_point lastActive{};
};

struct Binding {
    Slot a, b;
    Clock::time_point created;
    Token token{};
    bool paired() const { return b.address.sin_family == AF_INET; }
};

struct DiscoveryStream {
    enum class Role { Unclassified, Host, Lookup, Data };
    sockaddr_in peer;
    Clock::time_point deadline;
    Role role = Role::Unclassified;
};

// Two TCP connections sharing a token. Until both sides arrive, records from
// the first side are queued (bounded) so the handshake can start immediately.
struct TcpPair {
    TcpStream* first;
    Clock::time_point since;
    std::vector<uint8_t> backlog;
    size_t records = 0;
    std::vector<uint8_t> reverse;
    bool reverseNext = false;
    struct WriteProgress {
        uint64_t completed = 0;
        Clock::time_point stalled{};
    } progress[2];
};

struct Server {
    uv_udp_t socket{};
    uv_udp_t natSocket{};
    relayd::TcpListener tcpServer;
    bool tcpActive = false;
    uv_timer_t sweepTimer{};
    uv_timer_t heartbeatTimer{};
    uv_timer_t creditTimer{};
    std::map<Token, relayd::RelayCredit> credits;
    sockaddr_in master{};
    std::string masterSecret;  // registration credential, must match the master's --forwarder-secret
    uint16_t listenPort = remoteflash::relay::kDefaultForwarderPort;
    uint16_t advertisePort = 0;  // 0 = advertise the listen port; override when published/NATed elsewhere
    uint32_t advertiseNbo = 0;  // 0 = master uses the source address of the hello
    std::string region;         // reported to the master for region-aware scheduling
    std::map<Token, Binding> bindings;
    // Map nodes have stable addresses. Remove routes before erasing their binding.
    std::unordered_map<uint64_t, Binding*> routes;
    std::map<uint32_t, std::pair<int, Clock::time_point>> newBindingsByIp;
    std::map<Token, TcpPair> tcpPairs;
    std::unique_ptr<Rendezvous> discovery;
    std::map<TcpStream*, DiscoveryStream> streams;
    std::map<uint32_t, size_t> streamsByIp;
    TcpStream* masterTcp = nullptr;  // registration channel for the TCP plane
};

// Fixed-window rate limiter keyed by source IP (address bytes only, not the
// port). Returns true when the creation of a new binding from this address
// is within budget.
bool newBindingAllowed(Server& srv, const sockaddr_in& from) {
    const auto t = Clock::now();
    auto& e = srv.newBindingsByIp[from.sin_addr.s_addr];
    if (t - e.second > kNewBindingWindow)
        e = {0, t};
    if (e.first >= kMaxNewBindingsPerWindow)
        return false;
    ++e.first;
    return true;
}

bool tcpNewBindingAllowed(Server& srv, TcpStream& stream) {
    sockaddr_in peer{};
    int len = sizeof(peer);
    if (uv_tcp_getpeername(&stream.handle, reinterpret_cast<sockaddr*>(&peer), &len) != 0)
        return false;
    return newBindingAllowed(srv, peer);
}

Token readToken(const uint8_t* data) {
    Token token;
    std::memcpy(token.data(), data + wire::kHeaderSize, token.size());
    return token;
}

void removeRoute(Server& srv, const Binding& binding, const Slot& slot) {
    // A worker endpoint may already have rebound to a newer token.
    const auto route = srv.routes.find(endpointKey(slot.address));
    if (route != srv.routes.end() && route->second == &binding)
        srv.routes.erase(route);
}

void drain(TcpPair& pair, relayd::RelayCredit& credit) {
    std::vector<uint8_t>* queues[] = {&pair.backlog, &pair.reverse};
    TcpStream* destinations[] = {pair.first->peer, pair.first};
    size_t sent[2]{};
    auto ready = [&](int i) {
        return sent[i] < queues[i]->size() && !destinations[i]->closing &&
               destinations[i]->inflightBytes + sent[i] < relayd::kTcpHighWater;
    };
    // Rotate on successful records, not timer ticks: a low-rate bucket can
    // take many ticks to refill. Preserve the turn even for a larger frame.
    while (ready(0) || ready(1)) {
        int i = pair.reverseNext ? 1 : 0;
        if (!ready(i))
            i ^= 1;
        const auto* head = queues[i]->data() + sent[i];
        const size_t n = head[0] | (size_t(head[1]) << 8);
        if (!credit.spend(n))
            break;
        sent[i] += n + 2;
        pair.reverseNext = i == 0;
    }
    for (int i : {0, 1}) {
        if (!sent[i])
            continue;
        auto& queue = *queues[i];
        auto& to = *destinations[i];
        relayd::tcpWrite(to, std::vector<uint8_t>(queue.begin(), queue.begin() + sent[i]));
        queue.erase(queue.begin(), queue.begin() + sent[i]);
        if (queue.size() < relayd::kTcpLowWater && to.peer)
            relayd::tcpQuotaPause(*to.peer, false);
    }
}

void serviceCredits(uv_timer_t* timer) {
    auto& srv = *static_cast<Server*>(timer->data);
    const auto now = Clock::now();
    for (auto it = srv.credits.begin(); it != srv.credits.end();) {
        auto& [token, credit] = *it;
        if (credit.closed && now >= credit.retire) {
            it = srv.credits.erase(it);
            continue;
        }
        if (credit.tcp && !credit.closed) {
            auto& pair = srv.tcpPairs.at(token);
            if (pair.first->peer) {
                drain(pair, credit);
                // A write completion, unlike reverse-direction traffic or
                // moving bytes into uv_write, proves this direction advanced.
                TcpStream* targets[] = {pair.first->peer, pair.first};
                for (int direction : {0, 1}) {
                    auto& target = *targets[direction];
                    auto& progress = pair.progress[direction];
                    if (!target.inflightBytes) progress.stalled = {};
                    else if (progress.stalled == Clock::time_point{} ||
                             progress.completed != target.completedWriteBytes)
                        progress.stalled = now;
                    progress.completed = target.completedWriteBytes;
                    if (progress.stalled != Clock::time_point{} &&
                        now - progress.stalled >= std::chrono::seconds(15))
                        relayd::tcpClose(*pair.first);
                }
                if (credit.blocked != Clock::time_point{} && now - credit.blocked >= std::chrono::seconds(10))
                    relayd::tcpClose(*pair.first);
            }
        }
        if (now >= credit.next) {
            const auto msg = credit.request(token, srv.masterSecret);
            relayd::sendTo(srv.socket, msg.data(), msg.size(), reinterpret_cast<const sockaddr*>(&srv.master));
        }
        ++it;
    }
}

void sweep(uv_timer_t* timer) {
    auto& srv = *static_cast<Server*>(timer->data);
    const auto t = Clock::now();
    if (srv.discovery) {
        srv.discovery->sweep();
        for (const auto& [stream, entry] : srv.streams)
            if (entry.role != DiscoveryStream::Role::Data && t >= entry.deadline)
                relayd::tcpClose(*stream);
    }
    std::erase_if(srv.bindings, [&](auto& entry) {
        auto& b = entry.second;
        if (t - std::max(b.a.lastActive, b.b.lastActive) <= kBindingIdleTtl &&
            (!srv.discovery || b.paired() || t - b.created < kTcpPairWaitTtl))
            return false;
        removeRoute(srv, b, b.a);
        if (!srv.discovery)
            srv.credits.at(entry.first).close();
        if (b.paired())
            removeRoute(srv, b, b.b);
        return true;
    });
    std::erase_if(srv.newBindingsByIp, [t](const auto& entry) { return t - entry.second.second > kNewBindingWindow; });
    for (auto& [token, pair] : srv.tcpPairs)
        if (!pair.first->peer && t - pair.since > kTcpPairWaitTtl)
            relayd::tcpClose(*pair.first);  // onTcpClosed removes the slot
}

void sendDiscovery(Server& srv, const std::vector<Rendezvous::Record>& records) {
    for (const auto& record : records) {
        if (record.peer.stream)
            relayd::tcpSend(*record.peer.stream, record.bytes.data(), record.size);
        else
            relayd::sendTo(srv.socket, record.bytes.data(), record.size,
                           reinterpret_cast<const sockaddr*>(&record.peer.address));
    }
}

bool validateBind(Server& srv, const uint8_t* data, size_t size, const Rendezvous::Peer& peer, bool established) {
    if (srv.discovery)
        return srv.discovery->validateBind(data, size, peer, established);
    return size == wire::kBindMacSize &&
           wire::verifyCreditTokenMac(data + wire::kHeaderSize, data + wire::kHeaderSize + wire::kTokenSize,
                                      srv.masterSecret);
}

// Relays with both sides attached, reported to the master as this node's load.
uint16_t activePairs(const Server& srv) {
    size_t count = 0;
    for (const auto& [token, binding] : srv.bindings)
        count += binding.paired();
    for (const auto& [token, pair] : srv.tcpPairs)
        count += pair.first->peer != nullptr;
    return static_cast<uint16_t>(std::min<size_t>(count, 0xffff));
}

size_t writeHello(const Server& srv, uint8_t* msg) {
    const uint16_t port = srv.advertisePort ? srv.advertisePort : srv.listenPort;
    uint8_t portNbo[2] = {static_cast<uint8_t>(port >> 8), static_cast<uint8_t>(port & 0xff)};
    uint8_t adv[4];
    std::memcpy(adv, &srv.advertiseNbo, 4);
    remoteflash::relay::writeForwarderHello(msg, portNbo, adv);
    relayd::signForwarderHello(msg, srv.masterSecret);
    const size_t n = remoteflash::relay::writeForwarderHelloExt(msg, activePairs(srv), srv.region);
    relayd::signForwarderHelloExt(msg, n, srv.masterSecret);
    return n;
}

void onTcpClosed(TcpStream& conn);

void onMasterTcpConnected(TcpStream& stream) {
    auto& srv = *static_cast<Server*>(stream.handle.loop->data);
    uint8_t msg[wire::kForwarderHelloExtMaxSize];
    const auto n = writeHello(srv, msg);
    relayd::tcpSend(stream, msg, n);
}

void heartbeat(uv_timer_t* timer) {
    auto& srv = *static_cast<Server*>(timer->data);
    uint8_t msg[wire::kForwarderHelloExtMaxSize];
    const size_t n = writeHello(srv, msg);
    relayd::sendTo(srv.socket, msg, n, reinterpret_cast<const sockaddr*>(&srv.master));
    // Never write to a pending connect. The success callback sends the first hello.
    if (!srv.tcpActive)
        return;
    if (srv.masterTcp) {
        if (!srv.masterTcp->onConnected)
            relayd::tcpSend(*srv.masterTcp, msg, n);
    } else if (auto* stream = relayd::connectTcp(srv.master)) {
        stream->onConnected = onMasterTcpConnected;
        stream->onClosed = onTcpClosed;
        srv.masterTcp = stream;
    }
}

void onBind(Server& srv, const uint8_t* data, size_t size, const sockaddr_in& from) {
    if (size < wire::kBindSize)
        return;
    const auto token = readToken(data);
    auto it = srv.bindings.find(token);
    if (!validateBind(srv, data, size, {from}, it != srv.bindings.end() && it->second.paired()))
        return;
    const auto key = endpointKey(from);
    const auto t = Clock::now();
    if (srv.discovery) {
        const auto owner = srv.routes.find(key);
        if (owner != srv.routes.end() && (it == srv.bindings.end() || owner->second != &it->second))
            return;
    }
    if (it == srv.bindings.end()) {
        if (srv.credits.contains(token) || srv.bindings.size() >= kMaxBindings || !newBindingAllowed(srv, from))
            return;
        auto& binding = srv.bindings[token];
        binding = {{from, t}, {}, t, token};
        if (!srv.discovery)
            srv.credits.try_emplace(token, false);
        srv.routes[key] = &binding;
        return;
    }
    auto& b = it->second;
    for (auto* slot : {&b.a, &b.b}) {
        if (endpointKey(slot->address) == key) {
            slot->lastActive = t;
            return;
        }
    }
    Slot* slot = &b.b;
    if (!b.paired()) {
        if (srv.discovery)
            srv.discovery->consumeToken(token.data());
        std::printf("udp paired %s with %s\n", endpointText(from).c_str(), endpointText(b.a.address).c_str());
    } else {
        // NAT remapping can replace only a silent owner, preferring A if both are idle.
        if (t - b.a.lastActive > kSlotReplaceAfterSilence)
            slot = &b.a;
        else if (t - b.b.lastActive <= kSlotReplaceAfterSilence)
            return;
        removeRoute(srv, b, *slot);
        std::printf("udp slot replaced for %s after peer silence\n", endpointText(from).c_str());
    }
    *slot = {from, t};
    srv.routes[key] = &b;
}

void onRecv(uv_udp_t* handle, ssize_t nread, const uv_buf_t* buf, const sockaddr* from, unsigned flags) {
    auto& srv = *static_cast<Server*>(handle->data);
    if (nread <= 0 || !from || from->sa_family != AF_INET || (flags & UV_UDP_PARTIAL))
        return;
    const auto* data = reinterpret_cast<const uint8_t*>(buf->base);
    const auto size = static_cast<size_t>(nread);
    if (wire::isControl(data, size)) {
        if (size < wire::kHeaderSize)
            return;
        const auto type = static_cast<wire::Type>(data[4]);
        const auto& address = *reinterpret_cast<const sockaddr_in*>(from);
        if (!srv.discovery && data[4] == relayd::RelayCredit::grant && size == relayd::RelayCredit::size &&
            endpointKey(address) == endpointKey(srv.master)) {
            auto it = srv.credits.find(readToken(data));
            if (it != srv.credits.end())
                it->second.apply(data, srv.masterSecret);
        } else if (srv.discovery && type == wire::Type::NatProbe) {
            if (size != wire::kNatProbeSize || !srv.discovery->allowRequest(address))
                return;
            uint8_t reply[wire::kNatReplySize];
            const auto n = wire::writeNatReply(reply, data + wire::kHeaderSize,
                                               reinterpret_cast<const uint8_t*>(&address.sin_addr),
                                               reinterpret_cast<const uint8_t*>(&address.sin_port));
            relayd::sendTo(srv.natSocket, reply, n, from);
            if (handle == &srv.socket)
                relayd::sendTo(srv.socket, reply, n, from);
        } else if (handle == &srv.socket && type == wire::Type::Bind) {
            onBind(srv, data, size, address);
        } else if (srv.discovery && handle == &srv.socket &&
                   (type == wire::Type::Register || type == wire::Type::LookupId)) {
            sendDiscovery(srv, srv.discovery->request({address}, data, size));
        }
        return;
    }
    if (handle != &srv.socket)
        return;

    // Opaque remoteflash traffic: forward to the token-bound peer verbatim.
    const auto key = endpointKey(*reinterpret_cast<const sockaddr_in*>(from));
    const auto route = srv.routes.find(key);
    if (route == srv.routes.end() || !route->second->paired())
        return;
    auto& b = *route->second;
    if (!srv.discovery && !srv.credits.at(b.token).spend(size))
        return;
    const bool isA = endpointKey(b.a.address) == key;
    (isA ? b.a : b.b).lastActive = Clock::now();
    const auto& peer = isA ? b.b : b.a;
    if (!relayd::sendTo(srv.socket, data, size, reinterpret_cast<const sockaddr*>(&peer.address)) && !srv.discovery)
        srv.credits.at(b.token).refund(size);
}

// ---------------------------------------------------------------------------
// TCP plane
// ---------------------------------------------------------------------------

// Paired records bypass this callback. Before pairing only discovery, a
// single authenticated Bind, and a bounded first-side backlog are possible.
void onTcpRecord(TcpStream& conn, const uint8_t* rec, size_t n) {
    auto& srv = *static_cast<Server*>(conn.handle.loop->data);
    if (conn.token) {
        auto& pair = srv.tcpPairs.at(*conn.token);
        if (conn.peer) {
            auto& q = pair.first == &conn ? pair.backlog : pair.reverse;
            relayd::appendRecord(q, rec, n);
            // uv_read_stop cannot cancel the remaining frames in this 64 KiB
            // read. Reserve headroom for them and a preceding partial frame.
            if (q.size() >= kTcpBacklogBytes - 65536 - remoteflash::kMaxRecordSize - 2)
                relayd::tcpQuotaPause(conn, true);
            return;
        }
        if (pair.records >= kTcpBacklogRecords ||
            pair.backlog.size() + remoteflash::kRecordLenSize + n > kTcpBacklogBytes) {
            relayd::tcpClose(conn);
            return;
        }
        relayd::appendRecord(pair.backlog, rec, n);
        ++pair.records;
        return;
    }
    const auto t = Clock::now();
    Rendezvous::Peer peer{};
    DiscoveryStream* discoveryStream = nullptr;
    if (srv.discovery) {
        discoveryStream = &srv.streams.at(&conn);
        peer = {discoveryStream->peer, &conn};
        if (n < wire::kHeaderSize || !wire::isControl(rec, n)) {
            relayd::tcpClose(conn);
            return;
        }
        const auto type = static_cast<wire::Type>(rec[4]);
        const auto role = discoveryStream->role;
        if (type == wire::Type::Register &&
            (role == DiscoveryStream::Role::Unclassified || role == DiscoveryStream::Role::Host)) {
            const auto records = srv.discovery->request(peer, rec, n);
            if (!records.empty() &&
                records.front().bytes[wire::kHeaderSize] == static_cast<uint8_t>(wire::Status::Ok)) {
                discoveryStream->role = DiscoveryStream::Role::Host;
                discoveryStream->deadline = t + std::chrono::seconds(35);
            }
            sendDiscovery(srv, records);
            return;
        }
        if (type == wire::Type::LookupId && role == DiscoveryStream::Role::Unclassified) {
            discoveryStream->role = DiscoveryStream::Role::Lookup;
            discoveryStream->deadline = t + std::chrono::seconds(2);
            sendDiscovery(srv, srv.discovery->request(peer, rec, n));
            return;
        }
        if (role != DiscoveryStream::Role::Unclassified || type != wire::Type::Bind) {
            relayd::tcpClose(conn);
            return;
        }
    }
    if (n < wire::kBindSize || !wire::isControl(rec, n) || static_cast<wire::Type>(rec[4]) != wire::Type::Bind ||
        !validateBind(srv, rec, n, peer, false)) {
        relayd::tcpClose(conn);
        return;
    }
    if (discoveryStream)
        discoveryStream->role = DiscoveryStream::Role::Data;
    const auto token = readToken(rec);
    auto it = srv.tcpPairs.find(token);
    if (it == srv.tcpPairs.end()) {
        if (srv.credits.contains(token) || srv.tcpPairs.size() >= kMaxBindings || !tcpNewBindingAllowed(srv, conn)) {
            relayd::tcpClose(conn);
            return;
        }
        conn.token = token;
        if (!srv.discovery)
            srv.credits.try_emplace(token, true);
        srv.tcpPairs.emplace(token, TcpPair{&conn, t, {}});
        return;
    }
    auto& pair = it->second;
    if (pair.first->peer || pair.first->closing) {
        relayd::tcpClose(conn);
        return;
    }
    if (srv.discovery)
        srv.discovery->consumeToken(token.data());
    conn.token = token;
    conn.peer = pair.first;
    pair.first->peer = &conn;
    std::printf("tcp paired\n");
    if (srv.discovery)
        relayd::tcpWrite(conn, std::move(pair.backlog));
    else
        conn.metered = pair.first->metered = true;
}

void onTcpClosed(TcpStream& conn) {
    auto& srv = *static_cast<Server*>(conn.handle.loop->data);
    if (srv.masterTcp == &conn) {
        srv.masterTcp = nullptr;  // re-dialed by the next heartbeat
        return;
    }
    if (srv.discovery) {
        srv.discovery->closed(conn);
        const auto entry = srv.streams.find(&conn);
        if (entry != srv.streams.end()) {
            const auto source = srv.streamsByIp.find(entry->second.peer.sin_addr.s_addr);
            if (--source->second == 0)
                srv.streamsByIp.erase(source);
            srv.streams.erase(entry);
        }
    }
    if (conn.token && !srv.discovery)
        srv.credits.at(*conn.token).close();
    if (conn.token)
        srv.tcpPairs.erase(*conn.token);
    if (conn.peer) {
        // Pending write callbacks may still run on the surviving handle.
        conn.peer->peer = nullptr;
        conn.peer->token.reset();
        relayd::tcpClose(*conn.peer);
    }
}

void onTcpIncoming(TcpStream& conn) {
    conn.onRecord = onTcpRecord;
    conn.onClosed = onTcpClosed;
    auto& srv = *static_cast<Server*>(conn.handle.loop->data);
    if (!srv.discovery)
        return;
    sockaddr_in peer{};
    int len = sizeof(peer);
    if (srv.streams.size() >= 8192 || uv_tcp_getpeername(&conn.handle, reinterpret_cast<sockaddr*>(&peer), &len) != 0) {
        relayd::tcpClose(conn);
        return;
    }
    auto& count = srv.streamsByIp[peer.sin_addr.s_addr];
    if (count >= 128) {
        relayd::tcpClose(conn);
        return;
    }
    ++count;
    srv.streams.emplace(&conn, DiscoveryStream{peer, Clock::now() + std::chrono::seconds(5)});
}

bool parsePort(std::string_view value, uint16_t& port) {
    const auto [end, error] = std::from_chars(value.data(), value.data() + value.size(), port);
    return error == std::errc{} && end == value.data() + value.size() && port != 0;
}

bool readSecretFile(const std::string& path, std::string& key) {
    char buffer[4097];
    std::ifstream file(path, std::ios::binary);
    file.read(buffer, sizeof(buffer));
    if (file.bad() || !file.eof() || file.gcount() == 0 || file.gcount() == sizeof(buffer))
        return false;
    key.assign(buffer, static_cast<size_t>(file.gcount()));
    if (!key.empty() && key.back() == '\n') {
        key.pop_back();
        if (!key.empty() && key.back() == '\r')
            key.pop_back();
    }
    const bool valid = !key.empty() && key.find_first_of(std::string_view("\r\n\0", 3)) == std::string::npos;
    sodium_memzero(buffer, sizeof(buffer));
    return valid;
}

int usage() {
    std::fprintf(stderr,
                 "usage: remoteflash_forwarder --master HOST[:PORT] [--master-secret SECRET] "
                 "[--master-secret-file FILE] [--port N] [--advertise-ip IPv4] [--advertise-port N] [--region NAME]\n"
                 "       remoteflash_forwarder --standalone --access-key-file FILE --state-file FILE "
                 "--advertise-ip IPv4 [--port N] [--advertise-port N] [--relay-only]\n"
                 "       remoteflash_forwarder --standalone --state-file FILE --forget-id ID\n");
    return 2;
}

}  // namespace

int main(int argc, char** argv) {
    std::setvbuf(stdout, nullptr, _IONBF, 0);
    Server srv;
    std::string masterSpec;
    std::string accessKeyFile, accessKey, stateFile, forgetId, masterSecretFile;
    bool standalone = false, relayOnly = false, masterOption = false;
    for (int i = 1; i < argc; ++i) {
        const std::string_view option = argv[i];
        if (option == "--standalone") {
            standalone = true;
            continue;
        }
        if (option == "--relay-only") {
            relayOnly = true;
            continue;
        }
        if (++i >= argc)
            return usage();
        const char* value = argv[i];
        if (option == "--port") {
            if (!parsePort(value, srv.listenPort))
                return usage();
        } else if (option == "--master") {
            masterSpec = value;
            masterOption = true;
        } else if (option == "--advertise-ip") {
            sockaddr_in tmp{};
            if (uv_ip4_addr(value, 0, &tmp) != 0)
                return usage();
            srv.advertiseNbo = tmp.sin_addr.s_addr;
        } else if (option == "--advertise-port") {
            if (!parsePort(value, srv.advertisePort))
                return usage();
        } else if (option == "--region") {
            srv.region = value;
            if (srv.region.empty() || !remoteflash::relay::validRegion(srv.region))
                return usage();
            masterOption = true;
        } else if (option == "--master-secret") {
            srv.masterSecret = value;
            masterOption = true;
        } else if (option == "--master-secret-file") {
            masterSecretFile = value;
            masterOption = true;
        } else if (option == "--access-key-file") {
            accessKeyFile = value;
        } else if (option == "--access-key") {
            accessKey = value;
        } else if (option == "--state-file") {
            stateFile = value;
        } else if (option == "--forget-id") {
            forgetId = value;
            if (forgetId.empty())
                return usage();
        } else {
            return usage();
        }
    }
    if (standalone) {
        if (masterOption || stateFile.empty() || (!accessKey.empty() && !accessKeyFile.empty()))
            return usage();
        if (!forgetId.empty()) {
            if (!accessKey.empty() || !accessKeyFile.empty())
                return usage();
            if (Rendezvous::forget(stateFile, forgetId))
                return 0;
            std::fprintf(stderr, "cannot forget ID: invalid ID or unavailable state file\n");
            return 1;
        }
        const uint16_t advertisedPort = srv.advertisePort ? srv.advertisePort : srv.listenPort;
        const auto ip = ntohl(srv.advertiseNbo);
        if (ip == 0 || ip >= 0xe0000000u || srv.listenPort > 65533 || advertisedPort > 65533)
            return usage();
        if (!accessKeyFile.empty() && !readSecretFile(accessKeyFile, accessKey)) {
            std::fprintf(stderr, "cannot read a nonempty access key file\n");
            return 1;
        }
        srv.discovery = std::make_unique<Rendezvous>();
        if (!srv.discovery->open(stateFile, std::move(accessKey), srv.advertiseNbo, advertisedPort, relayOnly)) {
            std::fprintf(stderr,
                         "standalone initialization failed: check the state file, access key and random source\n");
            return 1;
        }
    } else {
        if (masterSpec.empty() || relayOnly || !stateFile.empty() || !accessKeyFile.empty() || !accessKey.empty() ||
            !forgetId.empty())
            return usage();
        // The secret may come from a file so it stays out of the process command
        // line; giving both forms is ambiguous and rejected.
        if (!masterSecretFile.empty() && !srv.masterSecret.empty())
            return usage();
        if (!masterSecretFile.empty() && !readSecretFile(masterSecretFile, srv.masterSecret)) {
            std::fprintf(stderr, "cannot read a nonempty master secret file\n");
            return 1;
        }
        if (srv.masterSecret.empty())
            return usage();
        if (!relayd::resolveEndpoint(masterSpec.c_str(), wire::kDefaultPort, &srv.master)) {
            std::fprintf(stderr, "cannot resolve master %s\n", masterSpec.c_str());
            return 1;
        }
    }

    uv_loop_t* loop = uv_default_loop();
    loop->data = &srv;

    srv.socket.data = &srv;
    if (uv_udp_init(loop, &srv.socket) != 0 || !relayd::startSocket(srv.socket, srv.listenPort, onRecv)) {
        std::fprintf(stderr, "bind UDP %u failed\n", srv.listenPort);
        return 1;
    }
    if (standalone) {
        const auto natPort = static_cast<uint16_t>(srv.listenPort + 2);
        if (uv_udp_init(loop, &srv.natSocket) != 0 || !relayd::startSocket(srv.natSocket, natPort, onRecv)) {
            std::fprintf(stderr, "bind NAT probe UDP %u failed\n", natPort);
            return 1;
        }
        srv.natSocket.data = &srv;
        std::printf("remoteflash_forwarder standalone on UDP %u (NAT probe %u)\n", srv.listenPort, natPort);
    } else {
        std::printf("remoteflash_forwarder listening on UDP %u, registering with master %s\n", srv.listenPort,
                    endpointText(srv.master).c_str());
    }

    if (relayd::startTcpListener(srv.tcpServer, srv.listenPort, onTcpIncoming)) {
        srv.tcpActive = true;
        std::printf("remoteflash_forwarder listening on TCP %u\n", srv.listenPort);
    } else if (standalone) {
        std::fprintf(stderr, "bind TCP %u failed\n", srv.listenPort);
        return 1;
    } else {
        std::fprintf(stderr, "warning: cannot listen TCP %u, TCP forwarding unavailable\n", srv.listenPort);
    }

    uv_timer_init(loop, &srv.sweepTimer);
    srv.sweepTimer.data = &srv;
    const auto sweepMs = standalone ? 1000 : 5000;
    uv_timer_start(&srv.sweepTimer, sweep, sweepMs, sweepMs);

    // The heartbeat socket is the data-plane socket itself, so the master
    // observes exactly the address endpoints will use. The TCP hello rides a
    // persistent outbound connection re-dialed on failure.
    if (!standalone) {
        uv_timer_init(loop, &srv.creditTimer);
        srv.creditTimer.data = &srv;
        uv_timer_start(&srv.creditTimer, serviceCredits, 0, 10);
        uv_timer_init(loop, &srv.heartbeatTimer);
        srv.heartbeatTimer.data = &srv;
        uv_timer_start(&srv.heartbeatTimer, heartbeat, 0, 5000);
    }

    return uv_run(loop, UV_RUN_DEFAULT);
}
