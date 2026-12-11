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
#include <vector>

#include "common.h"
#include "standalone_rendezvous.h"

namespace {

using Clock = std::chrono::steady_clock;
using relayd::endpointKey;
using relayd::endpointText;
using relayd::TcpStream;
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
constexpr int kMaxTcpRecordsPerSecond = 2048;  // 144 fps x ~1400B plus headroom: ~1500 rec/s

struct Binding {
    sockaddr_storage a{}, b{};      // the two endpoints that presented the token
    bool hasA = false, hasB = false;
    Clock::time_point created{};
    Clock::time_point lastActive{};
    Clock::time_point lastActiveA{}, lastActiveB{};  // per-side liveness for slot replacement
};

struct TcpConnRate {
    int records = 0;
    Clock::time_point windowStart{};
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
    TcpStream* a = nullptr;
    TcpStream* b = nullptr;
    Clock::time_point since{};
    bool notified = false;  // pairing log printed once
    std::vector<std::vector<uint8_t>> backlog;
    size_t backlogBytes = 0;
};

struct Server {
    uv_udp_t socket{};
    uv_udp_t natSocket{};
    uv_tcp_t tcpServer{};
    bool tcpActive = false;
    uv_timer_t sweepTimer{};
    uv_timer_t heartbeatTimer{};
    sockaddr_in master{};
    bool hasMaster = false;
    std::string masterSecret;  // registration credential, must match the master's --forwarder-secret
    uint16_t listenPort = remoteflash::relay::kDefaultForwarderPort;
    uint16_t advertisePort = 0;  // 0 = advertise the listen port; override when published/NATed elsewhere
    uint32_t advertiseNbo = 0;  // 0 = master uses the source address of the hello
    std::string region;         // reported to the master for region-aware scheduling
    std::map<std::string, Binding> bindings;        // token hex -> UDP endpoints
    std::map<std::string, std::string> tokenByEndpoint;  // endpoint key -> token hex
    std::map<std::string, std::pair<int, Clock::time_point>> newBindingsByIp;  // ip key -> (count, window start)
    std::map<TcpStream*, std::string> tcpToken;  // bound TCP connections
    std::map<std::string, TcpPair> tcpPairs;     // token hex -> pair
    std::map<TcpStream*, TcpConnRate> tcpRates;
    std::unique_ptr<Rendezvous> discovery;
    std::map<TcpStream*, DiscoveryStream> streams;
    std::map<uint32_t, size_t> streamsByIp;
    TcpStream* masterTcp = nullptr;  // registration channel for the TCP plane
};

// Fixed-window rate limiter keyed by source IP (address bytes only, not the
// port). Returns true when the creation of a new binding from this address
// is within budget.
bool newBindingAllowed(Server& srv, const sockaddr* from) {
    if (from->sa_family != AF_INET)
        return true;
    const std::string key(reinterpret_cast<const char*>(&reinterpret_cast<const sockaddr_in*>(from)->sin_addr), 4);
    const auto t = Clock::now();
    auto& e = srv.newBindingsByIp[key];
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
    return newBindingAllowed(srv, reinterpret_cast<const sockaddr*>(&peer));
}

Clock::time_point now() {
    return Clock::now();
}

std::string tokenHex(const uint8_t* token) {
    char hex[remoteflash::relay::kTokenSize * 2 + 1] = {};
    for (size_t i = 0; i < remoteflash::relay::kTokenSize; ++i)
        std::snprintf(hex + i * 2, 3, "%02x", token[i]);
    return hex;
}

void sweep(uv_timer_t* timer) {
    auto& srv = *static_cast<Server*>(timer->data);
    const auto t = now();
    if (srv.discovery) {
        srv.discovery->sweep();
        for (const auto& [stream, entry] : srv.streams)
            if (entry.role != DiscoveryStream::Role::Data && t >= entry.deadline)
                relayd::tcpClose(*stream);
    }
    for (auto it = srv.bindings.begin(); it != srv.bindings.end();) {
        if (t - it->second.lastActive > kBindingIdleTtl ||
            (srv.discovery && !it->second.hasB && t - it->second.created >= kTcpPairWaitTtl)) {
            if (it->second.hasA)
                srv.tokenByEndpoint.erase(endpointKey(reinterpret_cast<const sockaddr*>(&it->second.a)));
            if (it->second.hasB)
                srv.tokenByEndpoint.erase(endpointKey(reinterpret_cast<const sockaddr*>(&it->second.b)));
            it = srv.bindings.erase(it);
        } else {
            ++it;
        }
    }
    for (auto it = srv.newBindingsByIp.begin(); it != srv.newBindingsByIp.end();) {
        if (t - it->second.second > kNewBindingWindow)
            it = srv.newBindingsByIp.erase(it);
        else
            ++it;
    }
    // Unpaired TCP slots older than the pairing budget die with their side.
    for (auto it = srv.tcpPairs.begin(); it != srv.tcpPairs.end();) {
        if (!it->second.b && t - it->second.since > kTcpPairWaitTtl) {
            if (it->second.a) {
                srv.tcpToken.erase(it->second.a);
                relayd::tcpClose(*it->second.a);
            }
            it = srv.tcpPairs.erase(it);
        } else {
            ++it;
        }
    }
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
    return size >= wire::kBindSize &&
           (srv.masterSecret.empty() ||
            (size >= wire::kBindMacSize &&
             wire::verifyTokenMac(data + wire::kHeaderSize, data + wire::kHeaderSize + wire::kTokenSize,
                                  srv.masterSecret)));
}

// Relays with both sides attached, reported to the master as this node's load.
uint16_t activePairs(const Server& srv) {
    size_t count = 0;
    for (const auto& [token, binding] : srv.bindings)
        count += binding.hasA && binding.hasB;
    for (const auto& [token, pair] : srv.tcpPairs)
        count += pair.a && pair.b;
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

void sendHello(Server& srv, TcpStream& stream) {
    uint8_t msg[remoteflash::relay::kForwarderHelloExtMaxSize];
    const size_t n = writeHello(srv, msg);
    relayd::tcpSend(stream, msg, n);
}

void onTcpClosed(TcpStream& conn);

void onMasterTcpConnected(TcpStream& stream, int status) {
    auto& srv = *static_cast<Server*>(stream.handle.loop->data);
    if (status == 0 && srv.masterTcp == &stream)
        sendHello(srv, stream);
}

void ensureMasterTcp(Server& srv) {
    if (!srv.hasMaster || srv.masterTcp)
        return;
    TcpStream* st = relayd::connectTcp(srv.master);
    if (!st)
        return;
    st->onConnected = onMasterTcpConnected;
    st->onClosed = onTcpClosed;
    srv.masterTcp = st;
}

void heartbeat(uv_timer_t* timer) {
    auto& srv = *static_cast<Server*>(timer->data);
    if (!srv.hasMaster)
        return;
    uint8_t msg[remoteflash::relay::kForwarderHelloExtMaxSize];
    const size_t n = writeHello(srv, msg);
    relayd::sendTo(srv.socket, msg, n, reinterpret_cast<const sockaddr*>(&srv.master));
    // The TCP registration only exists while our TCP listener works: never
    // advertise a plane we cannot serve.
    if (srv.tcpActive) {
        ensureMasterTcp(srv);
        if (srv.masterTcp)
            sendHello(srv, *srv.masterTcp);
    }
}

void onBind(Server& srv, const uint8_t* data, size_t size, const sockaddr* from, const std::string& fromKey) {
    if (size < wire::kBindSize)
        return;
    const auto* rawToken = data + wire::kHeaderSize;
    const std::string token = tokenHex(rawToken);
    const auto t = now();
    auto it = srv.bindings.find(token);
    if (!validateBind(srv, data, size, {*reinterpret_cast<const sockaddr_in*>(from)},
                      it != srv.bindings.end() && it->second.hasB))
        return;
    if (srv.discovery) {
        const auto owner = srv.tokenByEndpoint.find(fromKey);
        if (owner != srv.tokenByEndpoint.end() && owner->second != token)
            return;
    }
    if (it == srv.bindings.end()) {
        if (srv.bindings.size() >= kMaxBindings || !newBindingAllowed(srv, from))
            return;
        Binding b;
        std::memcpy(&b.a, from, relayd::endpointLen(from));
        b.hasA = true;
        b.created = t;
        b.lastActive = t;
        b.lastActiveA = t;
        srv.bindings[token] = b;
        srv.tokenByEndpoint[fromKey] = token;
        return;
    }
    Binding& b = it->second;
    const bool isA = b.hasA && endpointKey(reinterpret_cast<const sockaddr*>(&b.a)) == fromKey;
    const bool isB = b.hasB && endpointKey(reinterpret_cast<const sockaddr*>(&b.b)) == fromKey;
    if (isA || isB) {
        b.lastActive = t;
        (isA ? b.lastActiveA : b.lastActiveB) = t;
        return;
    }
    if (!b.hasB) {
        std::memcpy(&b.b, from, relayd::endpointLen(from));
        b.hasB = true;
        b.lastActive = t;
        b.lastActiveB = t;
        srv.tokenByEndpoint[fromKey] = token;
        if (srv.discovery)
            srv.discovery->consumeToken(rawToken);
        std::printf("udp paired %s with %s\n", endpointText(from).c_str(),
                    endpointText(reinterpret_cast<const sockaddr*>(&b.a)).c_str());
        return;
    }
    // Both slots are owned by other endpoints. Normally the established
    // pairing wins - except when one owner has gone silent, which is what a
    // NAT remapping of that endpoint looks like: its traffic simply stops
    // arriving from the old address. Hand the dead slot to the newcomer so
    // the relayed session heals instead of dying with the old mapping.
    const bool deadA = t - b.lastActiveA > kSlotReplaceAfterSilence;
    const bool deadB = t - b.lastActiveB > kSlotReplaceAfterSilence;
    if (!deadA && !deadB)
        return;
    sockaddr_storage& slot = deadA ? b.a : b.b;
    srv.tokenByEndpoint.erase(endpointKey(reinterpret_cast<const sockaddr*>(&slot)));
    std::memcpy(&slot, from, relayd::endpointLen(from));
    (deadA ? b.lastActiveA : b.lastActiveB) = t;
    b.lastActive = t;
    srv.tokenByEndpoint[fromKey] = token;
    std::printf("udp slot replaced for %s after peer silence\n", endpointText(from).c_str());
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
        if (srv.discovery && type == wire::Type::NatProbe) {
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
            onBind(srv, data, size, from, endpointKey(from));
        } else if (srv.discovery && handle == &srv.socket &&
                   (type == wire::Type::Register || type == wire::Type::LookupId)) {
            sendDiscovery(srv, srv.discovery->request({address}, data, size));
        }
        return;
    }
    if (handle != &srv.socket)
        return;

    // Opaque remoteflash traffic: forward to the token-bound peer verbatim.
    const std::string fromKey = endpointKey(from);
    auto tokIt = srv.tokenByEndpoint.find(fromKey);
    if (tokIt == srv.tokenByEndpoint.end())
        return;
    auto bindIt = srv.bindings.find(tokIt->second);
    if (bindIt == srv.bindings.end())
        return;
    Binding& b = bindIt->second;
    const bool isA = b.hasA && endpointKey(reinterpret_cast<const sockaddr*>(&b.a)) == fromKey;
    const sockaddr_storage& peer = isA ? b.b : b.a;
    if (!(isA ? b.hasB : b.hasA))
        return;
    b.lastActive = now();
    (isA ? b.lastActiveA : b.lastActiveB) = b.lastActive;
    relayd::sendTo(srv.socket, data, size, reinterpret_cast<const sockaddr*>(&peer));
}

// ---------------------------------------------------------------------------
// TCP plane
// ---------------------------------------------------------------------------

// Detach one connection from its pair, tearing the whole pairing down once a
// side is gone (both sides share one lifecycle).
void dropTcpStream(Server& srv, TcpStream& stream) {
    auto tokIt = srv.tcpToken.find(&stream);
    srv.tcpRates.erase(&stream);
    if (tokIt == srv.tcpToken.end())
        return;
    const std::string token = tokIt->second;
    srv.tcpToken.erase(tokIt);
    auto pairIt = srv.tcpPairs.find(token);
    if (pairIt == srv.tcpPairs.end())
        return;
    TcpPair& pair = pairIt->second;
    TcpStream* peer = pair.a == &stream ? pair.b : pair.a;
    std::printf("tcp stream dropped\n");
    srv.tcpPairs.erase(pairIt);
    if (peer && !peer->closing) {
        srv.tcpToken.erase(peer);
        srv.tcpRates.erase(peer);
        relayd::tcpClose(*peer);
    }
}

void flushBacklog(Server& srv, TcpPair& pair) {
    (void)srv;
    for (const auto& rec : pair.backlog)
        if (pair.b && !pair.b->closing)
            relayd::tcpSend(*pair.b, rec.data(), rec.size());
    pair.backlog.clear();
    pair.backlogBytes = 0;
}

void onTcpRecord(TcpStream& conn, const uint8_t* rec, size_t n) {
    auto& srv = *static_cast<Server*>(conn.handle.loop->data);
    const auto t = now();
    if (conn.closing)
        return;
    auto tokIt = srv.tcpToken.find(&conn);
    if (tokIt == srv.tcpToken.end()) {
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
        // Strict record-rate limiting applies only before Bind: paired data
        // connections carry video at up to the configured bitrate and are
        // flow-controlled by TCP backpressure, never by dropping records.
        auto& rate = srv.tcpRates[&conn];
        if (t - rate.windowStart > std::chrono::seconds(1)) {
            rate.windowStart = t;
            rate.records = 0;
        }
        if (++rate.records > kMaxTcpRecordsPerSecond) {
            std::printf("tcp record flood before bind, closing\n");
            relayd::tcpClose(conn);
            return;
        }
        // First record must be a Bind.
        if (n < wire::kBindSize || !wire::isControl(rec, n) || static_cast<wire::Type>(rec[4]) != wire::Type::Bind) {
            std::printf("tcp first record rejected (n=%zu magic=%.4s type=%u)\n", n,
                        n >= 4 ? reinterpret_cast<const char*>(rec) : "????", n >= 5 ? rec[4] : 0);
            relayd::tcpClose(conn);
            return;
        }
        if (!validateBind(srv, rec, n, peer, false)) {
            relayd::tcpClose(conn);
            return;
        }
        if (discoveryStream)
            discoveryStream->role = DiscoveryStream::Role::Data;
        const auto* rawToken = rec + wire::kHeaderSize;
        const std::string token = tokenHex(rawToken);
        auto pairIt = srv.tcpPairs.find(token);
        if (pairIt == srv.tcpPairs.end()) {
            if (srv.tcpPairs.size() >= kMaxBindings || !tcpNewBindingAllowed(srv, conn)) {
                relayd::tcpClose(conn);
                return;
            }
            TcpPair pair;
            pair.a = &conn;
            pair.since = t;
            srv.tcpToken[&conn] = token;
            srv.tcpPairs.emplace(token, std::move(pair));
            return;
        }
        TcpPair& pair = pairIt->second;
        if (pair.b) {
            // Fully paired token: a third connection is rejected (§1).
            relayd::tcpClose(conn);
            return;
        }
        if (pair.a == &conn)
            return;  // duplicate bind on the owning side
        // A slot released by a dead first side: adopt the newcomer as side a.
        if (!pair.a || pair.a->closing) {
            pair.a = &conn;
            pair.since = t;
            srv.tcpToken[&conn] = token;
            return;
        }
        pair.b = &conn;
        if (srv.discovery)
            srv.discovery->consumeToken(rawToken);
        srv.tcpToken[&conn] = token;
        conn.backSource = pair.a;
        pair.a->backSource = &conn;
        if (!pair.notified) {
            pair.notified = true;
            std::printf("tcp paired\n");
        }
        flushBacklog(srv, pair);
        return;
    }

    const std::string& token = tokIt->second;
    auto pairIt = srv.tcpPairs.find(token);
    if (pairIt == srv.tcpPairs.end())
        return;
    TcpPair& pair = pairIt->second;
    if (&conn == pair.a) {
        if (!pair.b) {
            // Partner not connected yet: queue with a hard budget.
            if (pair.backlog.size() >= kTcpBacklogRecords || pair.backlogBytes + n > kTcpBacklogBytes) {
                std::printf("tcp pair backlog overflow, closing\n");
                relayd::tcpClose(conn);
                return;
            }
            pair.backlog.emplace_back(rec, rec + n);
            pair.backlogBytes += n;
            return;
        }
        relayd::tcpSend(*pair.b, rec, n);
    } else if (&conn == pair.b) {
        relayd::tcpSend(*pair.a, rec, n);
    }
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
    dropTcpStream(srv, conn);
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
    srv.streams.emplace(&conn, DiscoveryStream{peer, now() + std::chrono::seconds(5)});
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
        if (!relayd::resolveEndpoint(masterSpec.c_str(), wire::kDefaultPort, &srv.master)) {
            std::fprintf(stderr, "cannot resolve master %s\n", masterSpec.c_str());
            return 1;
        }
        srv.hasMaster = true;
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
                    endpointText(reinterpret_cast<const sockaddr*>(&srv.master)).c_str());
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
        uv_timer_init(loop, &srv.heartbeatTimer);
        srv.heartbeatTimer.data = &srv;
        uv_timer_start(&srv.heartbeatTimer, heartbeat, 0, 5000);
    }

    const int rc = uv_run(loop, UV_RUN_DEFAULT);
    if (srv.tcpActive)
        delete static_cast<std::function<void(relayd::TcpStream&)>*>(srv.tcpServer.data);
    return rc;
}
