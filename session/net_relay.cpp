// Rendezvous: master lookups over UDP and TCP, pairing with the forwarder,
// hole punching, NAT probing and the TCP-plane candidates they produce.

#include <array>
#include <cstring>

#include "net_session.h"
#include "remoteflash/clock.h"
#include "remoteflash/log.h"
#include "remoteflash/relay_auth.h"
#include "remoteflash/relay_protocol.h"

namespace remoteflash {

namespace {
// UDP gets a short head start: enough for a normal lookup + handshake, short
// enough that a UDP-throttled network does not spend two seconds waiting.
// The first proved candidate still wins, so this only adds a parallel path.
constexpr uint64_t kTcpRaceDelayUs = 600'000;
// Once TCP has been tried, retry the lookup at this cadence until one live
// TCP candidate exists (or UDP activates and the standby timer takes over).
constexpr uint64_t kTcpRetryUs = 2'000'000;

size_t writeLookup(uint8_t* out, const std::string& id, std::span<const uint8_t> grant, const std::string& key) {
    const size_t n = relay::writeLookupId(out, id.c_str());
    if (grant.size() == kGrantSize)
        return relay::appendAccountAuth(out, n, grant.data(), grant.size());
    if (!grant.empty())
        return 0;
    return key.empty() ? n : relay::appendAccessKeyAuth(out, n, key);
}
}  // namespace

void StreamClient::NetSession::pumpNatProbe(uint64_t now) {
    if (!udpPathDead)
        natProbe.sendDue(now, [&](const Endpoint& to, std::span<const uint8_t> data) { client.sock_.send(to, data); });
    if (natProbe.done() && !natTypeLogged) {
        natTypeLogged = true;
        remoteflash::log::info("event=nat_probe result=%s\n", clientDiagToken(natTypeName(natProbe.type())).c_str());
    }
}

void StreamClient::NetSession::pumpRendezvous(uint64_t now) {
    // UDP rendezvous cadence (id mode): retry until something activates.
    const bool openInFlight = pending && pending->kind == Xport::Udp && pending->proofed;
    if (client.idMode_ && client.relayEnabled_ && !udpPathDead && !active && !openInFlight) {
        const bool expired = udpLookupSentUs == 0 || now - udpLookupSentUs >= 2'000'000;
        const bool stalePair = udpPairedAtUs != 0 && now - udpPairedAtUs >= 5'000'000 && !anyUdpProofed();
        if ((expired || stalePair) && (!forwardTofu() || !latestUdpCandidate(&Candidate::relay))) {
            uint8_t msg[relay::kLookupIdSize + relay::kAuthHeaderSize + kGrantSize];
            const auto grant = forwardTofu() ? std::vector<uint8_t>{} : client.sessionGrantSnapshot();
            const size_t sz = writeLookup(msg, client.deviceId_, grant, client.relayKey_);
            if (sz)
                client.sock_.send(masterUdp, {msg, sz});
            udpLookupSentUs = now;
            if (firstLookupUs == 0)
                firstLookupUs = now;
            if (stalePair)
                udpPairedAtUs = 0;  // the fresh reply re-arms it
        }
        // Parallel TCP race: one lookup is enough to compare a TCP path while
        // UDP is still trying. A UDP path that proves later can still win.
        if (!tcpRaceTriggered && firstLookupUs != 0 && now - firstLookupUs >= kTcpRaceDelayUs && !anyUdpProofed()) {
            tcpRaceTriggered = true;
            tcpLookupNextUs = 0;
            remoteflash::log::info("client: no udp proof yet, starting tcp race\n");
        }
    }

    // TCP lookup scheduling: the initial race when UDP has no proof yet. While
    // a session is live, the standby warm-up below keeps one TCP path around.
    if (tcpPlaneEnabled && !tcpCandidateLive() && !active && tcpRaceTriggered && now >= tcpLookupNextUs &&
        !(forwardTofu() && hostKeyPending)) {
        tcpLookupNextUs = now + kTcpRetryUs;
        startTcpLookup();
    }

    // Master job watchdog (covers dial hangs without callbacks).
    for (auto it = masterJobs.begin(); it != masterJobs.end();) {
        if (now > (*it)->startedUs + 12'000'000) {
            auto conn = (*it)->conn;
            it = masterJobs.erase(it);
            if (conn)
                conn->close();
        } else {
            ++it;
        }
    }
}

// Shared LookupReply validation. Keeping the zero-key rejection and the
// TOFU pin decision in one place prevents UDP/TCP policy drift.
bool StreamClient::NetSession::decodeLookup(const uint8_t* buf, size_t n, LookupAnswer& out, bool& lookupMiss,
                                            bool& noForwarder) {
    remoteflash::relay::LookupReplyView reply;
    if (!remoteflash::relay::readLookupReply(buf, n, reply))
        return false;
    lookupMiss = reply.status == remoteflash::relay::Status::NotFound;
    noForwarder = managed() && reply.status == remoteflash::relay::Status::NoForwarder;
    if (reply.status == remoteflash::relay::Status::Unauthorized) {
        remoteflash::log::error(
            "client: master rejected the relay credential for id %s; check the relay key or sign in again\n",
            client.deviceId_.c_str());
        client.stats.failReason = forwardTofu() ? kSessionFailForwardAccessKeyRejected : kSessionFailRelayAuth;
        client.run_ = false;
        return false;
    }
    if (reply.status != remoteflash::relay::Status::Ok)
        return false;  // NotFound and NoForwarder do not produce a pairing.
    out.forwarder = endpointFromWire(reply.fwdIpNbo, reply.fwdPortNbo);
    out.token = reply.token;
    out.mac = reply.tokenMac;
    std::memcpy(out.hostKey.data(), reply.hostKey, out.hostKey.size());
    static const std::array<uint8_t, 32> zero{};
    if (out.hostKey == zero) {
        remoteflash::log::error(
            "client: master returned no host identity key for id %s "
            "(v3 requires one - upgrade the master)\n",
            client.deviceId_.c_str());
        client.stats.failReason = kSessionFailBadSignature;
        client.run_ = false;
        return false;
    }
    const std::optional<std::array<uint8_t, 32>> suppliedKey = out.hostKey;
    const bool changed =
        forwardTofu()
            ? (pinnedHostKey && *pinnedHostKey != out.hostKey) || (hostKeyPending && hostKeyCandidate != out.hostKey)
            : decideHostKey(pinnedHostKey, suppliedKey, expectedHostKey) == HostKeyDecision::Refuse;
    if (changed) {
        // Keep the device ID and failure meaning; never persist the local
        // known_hosts path in the client log.
        remoteflash::log::error(
            "client: host identity key CHANGED for id %s - reinstalled host or "
            "compromised key supply; refusing to connect (reset the host key pin to retry)\n",
            client.deviceId_.c_str());
        client.stats.failReason = kSessionFailHostKeyChanged;
        client.run_ = false;
        return false;
    }
    return true;
}

void StreamClient::NetSession::handleUdpLookupReply(const LookupAnswer& answer) {
    if (active)
        return;  // a late offer must not disturb the live session
    Candidate* udpCand = latestUdpCandidate(&Candidate::relay);
    if (forwardTofu() && hostKeyPending)
        return;
    if (!udpCand) {
        udpCand = makeCandidate(Xport::Udp).get();
        udpCand->relay = true;
    }
    if (forwardTofu()) {
        udpLookupHostKey = answer.hostKey;
        udpCand->lookupHostKey = answer.hostKey;
    }
    const uint64_t now = nowUs();
    const bool tokenChanged = !udpCand->binding.matches(answer.token);
    const bool moved = udpCand->udp != answer.forwarder;
    udpCand->binding.assign(answer.token, answer.mac);
    udpCand->udp = answer.forwarder;
    udpCand->bindEp = answer.forwarder;
    udpPairedAtUs = now;
    if (tokenChanged || moved) {
        // Fresh rendezvous epoch (initial pairing, or a NAT change that forced
        // a re-lookup): bind immediately and do not let the TTL retire it.
        udpCand->lastBindUs = 0;
        udpCand->createdAtUs = now;
        remoteflash::log::info("client: paired through udp forwarder %s\n", answer.forwarder.toString().c_str());
    }
}

auto StreamClient::NetSession::latestUdpCandidate(bool Candidate::* role) -> Candidate* {
    for (auto it = cands.rbegin(); it != cands.rend(); ++it) {
        Candidate& c = **it;
        if (c.kind == Xport::Udp && !c.drop && c.*role)
            return &c;
    }
    return nullptr;
}

bool StreamClient::NetSession::handleRelayDatagram(const Endpoint& from, const uint8_t* buf, size_t n) {
    if (client.relayEnabled_ && from.ip == masterUdp.ip && natProbe.feed(from, buf, n))
        return true;
    // Punch datagrams arrive straight from the host. Their source is the only
    // endpoint a symmetric host NAT lets us reach, so a direct candidate
    // follows the punch source (same IP only: a spoofed punch must not
    // redirect our hellos to an arbitrary address).
    if (!client.forceRelay_ && client.idMode_ && n >= remoteflash::relay::kPunchSize &&
        remoteflash::relay::isControl(buf, n) &&
        static_cast<remoteflash::relay::Type>(buf[4]) == remoteflash::relay::Type::Punch) {
        Candidate* direct = latestUdpCandidate(&Candidate::direct);
        if (direct && !(forwardTofu() && hostKeyPending) && from.ip == direct->udp.ip && from != direct->udp) {
            direct->udp = from;
            remoteflash::log::info("client: direct path follows punch source %s\n", from.toString().c_str());
        }
        return true;
    }
    // Master rendezvous replies are plaintext pairing hints.
    if (client.relayEnabled_ && from == masterUdp && n >= remoteflash::relay::kHeaderSize + 1 &&
        remoteflash::relay::isControl(buf, n)) {
        const auto type = static_cast<remoteflash::relay::Type>(buf[4]);
        if (type == remoteflash::relay::Type::LookupReply) {
            LookupAnswer answer;
            if (decodeLookup(buf, n, answer, udpLookupMiss, udpNoForwarder))
                handleUdpLookupReply(answer);
        } else if (type == remoteflash::relay::Type::PeerInfo && !client.forceRelay_ && client.idMode_) {
            if (forwardTofu() && (!udpLookupHostKey || hostKeyPending))
                return true;
            remoteflash::relay::PeerInfoView peer;
            if (!remoteflash::relay::readPeerInfo(buf, n, peer))
                return true;
            const Endpoint ep = endpointFromWire(peer.ipNbo, peer.portNbo);
            Candidate* direct = latestUdpCandidate(&Candidate::direct);
            if (!direct) {
                direct = makeCandidate(Xport::Udp).get();
                direct->direct = true;
            }
            if (forwardTofu())
                direct->lookupHostKey = udpLookupHostKey;
            if (direct->udp != ep) {
                direct->udp = ep;
                direct->createdAtUs = nowUs();
                remoteflash::log::info("client: hole punching towards %s\n", ep.toString().c_str());
            }
        }
        return true;
    }
    return false;
}

void StreamClient::NetSession::handleMasterTcpRecord(const uint8_t* rec, size_t n) {
    LookupAnswer answer;
    if (!decodeLookup(rec, n, answer, tcpLookupMiss, tcpNoForwarder))
        return;
    startTcpCandidate(answer);
}

std::optional<TcpProxy> StreamClient::NetSession::resolveRelayProxy(const std::string& destination) {
    if (!client.relayProxyResolver_)
        return client.relayProxy_;
    char host[256]{};
    int port = 0;
    const auto route = client.relayProxyResolver_(destination.c_str(), host, sizeof(host), &port);
    if (route == 0)
        return TcpProxy{};
    if ((route == 1 || route == 2) && port > 0 && port <= 65535 && host[0] && !host[255])
        return TcpProxy{host, static_cast<uint16_t>(port), route == 2};
    remoteflash::log::warn("client: cannot resolve proxy for %s\n", destination.c_str());
    return std::nullopt;
}

void StreamClient::NetSession::startTcpCandidate(const LookupAnswer& answer) {
    if (tcpCandidateLive())
        return;  // one TCP standby is enough to compare against UDP
    const auto& fwd = answer.forwarder;
    const auto proxy = resolveRelayProxy(fwd.toString());
    if (!proxy)
        return;
    auto sp = makeCandidate(Xport::Tcp);
    Candidate* raw = sp.get();
    raw->binding.assign(answer.token, answer.mac);
    if (forwardTofu())
        raw->lookupHostKey = answer.hostKey;
    raw->udp = fwd;
    auto tcp = std::make_shared<TcpConn>();
    raw->tcp = tcp;
    std::weak_ptr<Candidate> weak(sp);
    const Endpoint dest = fwd;
    const bool ok = tcp->start(
        dest,
        [&, weak, dest] {
            auto s = weak.lock();
            if (!s || s->drop || !s->tcp || !s->binding)
                return;
            if (sendForwarderBind(*s)) {
                s->tcpBound = true;  // Bind must be the stream's first record
                remoteflash::log::info("client: bound tcp candidate %llu to forwarder %s\n",
                                       static_cast<unsigned long long>(s->id), dest.toString().c_str());
            }
        },
        [&, weak](const uint8_t* rec, size_t rn) {
            auto s = weak.lock();
            if (!s)
                return;
            std::vector<uint8_t> copy(rec, rec + rn);
            runOnLoop([&, s, copy] {
                if (!s->drop)
                    handleSessionRecord(*s, copy.data(), copy.size());
            });
        },
        [&, weak] {
            auto s = weak.lock();
            if (!s)
                return;
            runOnLoop([&, s] {
                if (s->drop)
                    return;  // closed by us as part of the teardown
                remoteflash::log::info("client: tcp candidate %llu closed by the peer\n",
                                       static_cast<unsigned long long>(s->id));
                // An active TCP path that dies must not linger as a live
                // candidate: it would block the next TCP lookup for its TTL.
                killCandidate(*s);
            });
        },
        TcpConn::kDefaultConnectTimeoutMs, *proxy);
    if (!ok) {
        remoteflash::log::warn("client: cannot start tcp connection to %s\n", fwd.toString().c_str());
        killCandidate(*raw);
    }
}

void StreamClient::NetSession::startTcpLookup() {
    if (!masterTcp.port)
        return;
    const auto authority = (masterHost.find(':') == std::string::npos ? masterHost : "[" + masterHost + "]") + ":" +
                           std::to_string(masterTcp.port);
    const auto proxy = resolveRelayProxy(authority);
    if (!proxy)
        return;
    auto destination = masterTcp;
    if (client.relayProxyResolver_ && !*proxy) {
        const auto direct = Endpoint::resolve(masterHost, masterTcp.port);
        if (!direct) {
            remoteflash::log::warn("client: cannot resolve master %s\n", authority.c_str());
            return;
        }
        destination = *direct;
    }
    auto job = std::make_shared<MasterJob>();
    job->startedUs = nowUs();
    job->conn = std::make_shared<TcpConn>();
    masterJobs.push_back(job);
    std::weak_ptr<MasterJob> jobWeak(job);
    std::weak_ptr<TcpConn> connWeak(job->conn);
    const std::string id = client.deviceId_;
    const std::string relayKey = client.relayKey_;
    const auto sessionGrant = forwardTofu() ? std::vector<uint8_t>{} : client.sessionGrantSnapshot();
    const auto finish = [this, jobWeak, connWeak] {
        auto job = jobWeak.lock();
        auto conn = connWeak.lock();
        if (!job || !conn || job->conn != conn)
            return false;
        std::erase(masterJobs, job);
        conn->close();
        return true;
    };
    const bool ok = job->conn->start(
        destination,
        [connWeak, id, relayKey, sessionGrant] {
            auto conn = connWeak.lock();
            if (!conn || !conn->connected())
                return;
            uint8_t rec[relay::kLookupIdSize + relay::kAuthHeaderSize + kGrantSize];
            const size_t n = writeLookup(rec, id, sessionGrant, relayKey);
            if (n)
                conn->sendRecord({rec, n});
        },
        [this, finish](const uint8_t* rec, size_t n) {
            runOnLoop([this, finish, copy = std::vector<uint8_t>(rec, rec + n)] {
                if (finish())
                    handleMasterTcpRecord(copy.data(), copy.size());
            });
        },
        [this, finish] { runOnLoop([finish] { finish(); }); }, TcpConn::kDefaultConnectTimeoutMs, *proxy, masterHost);
    if (!ok) {
        std::erase(masterJobs, job);
        remoteflash::log::warn("client: cannot dial master over tcp\n");
    } else {
        remoteflash::log::info("client: looking up device id over tcp\n");
    }
}

}  // namespace remoteflash
