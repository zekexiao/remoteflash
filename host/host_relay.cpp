// Relay-facing glue: everything that talks to the master and the forwarder,
// plus the small RelayHost overrides that connect it to the session.

#include "host_relay.h"

#include <algorithm>
#include <cstring>
#include <utility>

#include "host_network_impl.h"
#include "remoteflash/clock.h"
#include "remoteflash/log.h"
#include "remoteflash/relay_auth.h"

RelayLink::RelayLink(UvSocket& sock, RelayHost& host, const HostIdentity& identity, std::string deviceId,
                     std::optional<Endpoint> relayEp, bool forceRelay, std::string relayKey,
                     std::vector<uint8_t> accountCert, Passwords& passwords)
    : sock(sock),
      host(host),
      identity(identity),
      deviceId(std::move(deviceId)),
      relayEp(std::move(relayEp)),
      forceRelay(forceRelay),
      relayKey(std::move(relayKey)),
      accountCert(std::move(accountCert)),
      passwords(passwords) {}

void RelayLink::start(uint64_t nowUs) {
    if (relayEp && !forceRelay)
        natProbe.start(*relayEp, nowUs);
}

void RelayLink::pump(uint64_t now) {
    if (!confirmedPolicy.empty()) {
        const auto serial = relay::readLe64(confirmedPolicy.data() + 45);
        if (host.resourcePolicyResult(serial, false) == false) {
            if (confirmedUdp)
                sendPolicyAck(confirmedPolicy, false, false);
            if (masterTcp && confirmedTcp.lock() == masterTcp)
                sendPolicyAck(confirmedPolicy, false, true);
            confirmedPolicy.clear();
        }
    }
    if (!pendingPolicy.empty()) {
        const uint64_t serial = relay::readLe64(pendingPolicy.data() + 45);
        if (auto result = host.resourcePolicyResult(serial, now >= pendingPolicySinceUs + 3'000'000)) {
            if (pendingUdp)
                sendPolicyAck(pendingPolicy, *result, false);
            if (masterTcp && pendingTcp.lock() == masterTcp)
                sendPolicyAck(pendingPolicy, *result, true);
            pendingPolicy.clear();
            pendingUdp = false;
            pendingTcp.reset();
        }
    }
    natProbe.sendDue(now, [&](const Endpoint& to, std::span<const uint8_t> data) { sock.send(to, data); });
    if (natProbe.done() && !natTypeLogged) {
        natTypeLogged = true;
        remoteflash::log::info("nat type: %s\n", natTypeName(natProbe.type()));
    }
    ensureMasterTcp();
    sendRegistration();
    sendPunch();
    sendBind();
}

bool RelayLink::consumeProbe(const Endpoint& from, const uint8_t* data, size_t n) {
    return relayEp && from.ip == relayEp->ip && natProbe.feed(from, data, n);
}

bool RelayLink::consumeControl(const Endpoint& from, const uint8_t* data, size_t n) {
    if (n < 5 || !relayEp || !(from == *relayEp) || !remoteflash::relay::isControl(data, n))
        return false;
    handleMasterRecord(data, n, false);
    return true;
}

bool RelayLink::blockedSource(const Endpoint& from) const {
    if (!forceRelay || !relayEp)
        return false;
    return !isForwarder(from);
}

bool RelayLink::isForwarder(const Endpoint& from) const {
    return (forwarderEp && from == *forwarderEp) ||
           std::find(allowedForwarders.begin(), allowedForwarders.end(), from) != allowedForwarders.end();
}

void RelayLink::shutdown() {
    if (masterTcp) {
        auto conn = masterTcp;
        masterTcp.reset();
        conn->close();
    }
}

void RelayLink::grantStatus(const SessionGrant& grant, bool active) {
    if (!relayEp || !identity.valid || accountCert.empty())
        return;
    const auto record =
        relay::leaseRecord(relay::Type::GrantStatus, grant.device, grant.jti, active, relay::authNowSec(), identity.sk);
    if (!record[0])
        return;
    sock.send(*relayEp, record);
    if (masterTcp && masterReady)
        masterTcp->sendRecord(record);
}

void RelayLink::fileBatchReport(const uint8_t batchId[16], uint8_t direction, uint8_t state, uint64_t declared,
                                uint64_t bytes) {
    if (!relayEp || !identity.valid || accountCert.empty() || deviceId.size() != relay::kIdSize)
        return;
    std::array<uint8_t, relay::kFileBatchReportSize> record{};
    std::memcpy(record.data(), relay::kMagic, 4);
    record[4] = static_cast<uint8_t>(relay::Type::FileBatchReport);
    std::memcpy(record.data() + 5, deviceId.data(), relay::kIdSize);
    std::memcpy(record.data() + 14, batchId, 16);
    record[30] = direction;
    record[31] = state;
    auto put64 = [&](size_t offset, uint64_t value) {
        for (unsigned i = 0; i < 8; ++i)
            record[offset + i] = static_cast<uint8_t>(value >> (i * 8));
    };
    put64(32, declared);
    put64(40, bytes);
    put64(48, relay::authNowSec());
    if (!identitySign(record.data() + relay::kFileBatchReportSignedSize,
                      std::span(record).first(relay::kFileBatchReportSignedSize), identity.sk))
        return;
    sock.send(*relayEp, record);
    if (masterTcp && masterReady)
        masterTcp->sendRecord(record);
}

void RelayLink::handleMasterRecord(const uint8_t* data, size_t n, bool tcp) {
    if (n == relay::kFileBatchReplySize && data[4] == static_cast<uint8_t>(relay::Type::FileBatchReply)) {
        host.fileBatchReply({data, n});
        return;
    }
    if (n == relay::LeaseRecord{}.size() && data[4] == static_cast<uint8_t>(relay::Type::RevokeGrant)) {
        host.revokeGrant({data, n});
        return;
    }
    remoteflash::relay::PairOfferView offer;
    if (remoteflash::relay::readPairOffer(data, n, offer)) {
        acceptPairOffer(offer.token, offer.tokenMac, remoteflash::endpointFromWire(offer.fwdIpNbo, offer.fwdPortNbo),
                        tcp);
        return;
    }
    remoteflash::relay::PeerInfoView peer;
    if (!tcp && !forceRelay && remoteflash::relay::readPeerInfo(data, n, peer)) {
        const Endpoint ep = remoteflash::endpointFromWire(peer.ipNbo, peer.portNbo);
        const uint64_t until = nowUs() + 10'000'000;
        bool updated = false;
        for (auto& p : punches) {
            if (p.ep == ep) {
                p.untilUs = until;
                p.lastPunchUs = 0;
                updated = true;
                break;
            }
        }
        if (!updated) {
            constexpr size_t kMaxPunchTargets = 8;
            if (punches.size() >= kMaxPunchTargets)
                punches.erase(punches.begin());
            punches.push_back({ep, until, 0});
        }
        remoteflash::log::info("hole punching towards %s\n", ep.toString().c_str());
        return;
    }
    if (n < remoteflash::relay::kRegisterAckSize || (tcp && !remoteflash::relay::isControl(data, n)) ||
        static_cast<remoteflash::relay::Type>(data[4]) != remoteflash::relay::Type::RegisterAck)
        return;
    if (!accountCert.empty() && data[5] == 0) {
        if (n != relay::kRegisterAckSize + ResourcePolicy::Size || deviceId.size() != relay::kIdSize)
            return;
        const auto bytes = std::span(data + relay::kRegisterAckSize, ResourcePolicy::Size);
        if (std::memcmp(bytes.data() + 4, deviceId.data(), relay::kIdSize))
            return;
        auto installed = host.applyPolicy(bytes);
        if (!installed)
            return;
        if (!*installed) {
            sendPolicyAck(bytes, false, tcp);
            return;
        }
        handleRegisterAck(relay::Status::Ok);
        const auto serial = relay::readLe64(bytes.data() + 45);
        if (!confirmedPolicy.empty() && relay::readLe64(confirmedPolicy.data() + 45) != serial)
            confirmedPolicy.clear();
        if (auto result = host.resourcePolicyResult(serial, false)) {
            sendPolicyAck(bytes, *result, tcp);
        } else {
            if (pendingPolicy.empty() || relay::readLe64(pendingPolicy.data() + 45) != serial) {
                pendingPolicy.assign(bytes.begin(), bytes.end());
                pendingPolicySinceUs = nowUs();
                pendingUdp = false;
                pendingTcp.reset();
            }
            if (tcp)
                pendingTcp = masterTcp;
            else
                pendingUdp = true;
        }
        return;
    }
    if (n != relay::kRegisterAckSize) {
        return;
    }
    handleRegisterAck(static_cast<remoteflash::relay::Status>(data[5]));
}

void RelayLink::sendPolicyAck(std::span<const uint8_t> bytes, bool applied, bool tcp) {
    if (applied) {
        if (confirmedPolicy.empty()) {
            confirmedPolicy.assign(bytes.begin(), bytes.end());
            confirmedUdp = false;
            confirmedTcp.reset();
        }
        if (tcp)
            confirmedTcp = masterTcp;
        else
            confirmedUdp = true;
    }
    const auto ack = ResourcePolicy::acknowledgement(bytes, identity.sk, applied);
    if (ack[0]) {
        if (tcp && masterTcp)
            masterTcp->sendRecord(ack);
        else if (!tcp && relayEp)
            sock.send(*relayEp, ack);
    }
}

void RelayLink::acceptPairOffer(const uint8_t* token, const uint8_t* mac, const Endpoint& fwd, bool tcp) {
    // An active session no longer defers a new pairing offer: a standby TCP
    // path is exactly what lets the client compare transports and switch
    // without a new rendezvous.
    remoteflash::log::info("pair offer (%s) via %s\n", tcp ? "tcp" : "udp", fwd.toString().c_str());
    if (!tcp) {
        // The UDP forwarder maps the host's single UDP socket endpoint to one
        // binding token at a time. Sending a second Bind to the same forwarder
        // while an active UDP path is already using it would hijack the first
        // client's traffic; the new client still has direct/hole-punch and TCP
        // relay paths available.
        if (host.udpForwarderBusy(fwd)) {
            remoteflash::log::info("udp forwarder %s already in use by an active path; keeping existing binding\n",
                                   fwd.toString().c_str());
            return;
        }
        binding.assign(token, mac);
        forwarderEp = fwd;
        if (std::find(allowedForwarders.begin(), allowedForwarders.end(), fwd) == allowedForwarders.end()) {
            if (allowedForwarders.size() >= 16)
                allowedForwarders.erase(allowedForwarders.begin());
            allowedForwarders.push_back(fwd);
        }
        pairOfferUs = nowUs();
        lastBindUs = 0;
        remoteflash::log::info("paired via udp forwarder %s\n", fwd.toString().c_str());
    }
    host.forwarderPaired(token, mac, fwd, tcp);
}

void RelayLink::sendBind() {
    if (!forwarderEp)
        return;
    const uint64_t now = nowUs();
    // The relay slot must stay warm while any live path uses the forwarder,
    // not just while the session runs on it: it is a measured standby.
    const bool relayPathAlive = host.udpPathAlive(*forwarderEp);
    if (now - pairOfferUs >= 30'000'000 && !relayPathAlive)
        return;
    if (now - lastBindUs < 2'000'000)
        return;
    lastBindUs = now;
    binding.send([&](std::span<const uint8_t> bytes) { sock.send(*forwarderEp, bytes); });
}

void RelayLink::sendPunch() {
    if (punches.empty())
        return;
    const uint64_t now = nowUs();
    for (auto it = punches.begin(); it != punches.end();) {
        if (now > it->untilUs) {
            it = punches.erase(it);
            continue;
        }
        if (now - it->lastPunchUs >= 500'000) {
            it->lastPunchUs = now;
            uint8_t msg[8];
            const size_t n = remoteflash::relay::writePunch(msg);
            sock.send(it->ep, {msg, n});
        }
        ++it;
    }
}

size_t RelayLink::writeRegistration(std::span<uint8_t> out) {
    namespace relay = remoteflash::relay;
    size_t n = relay::writeRegister(out.data(), deviceId.c_str(), identity.pk);
    if (!accountCert.empty()) {
        if (accountCert.size() != relay::kDeviceCertSize ||
            out.size() < relay::kRegisterAccountSize + relay::kRegisterProofSize)
            return 0;
        n = relay::appendAccountAuth(out.data(), n, accountCert.data(), accountCert.size());
        randombytes_buf(out.data() + n, relay::kRegisterProofNonceSize);
        n += relay::kRegisterProofNonceSize;
        if (!identitySign(out.data() + n, out.first(n), identity.sk))
            return 0;
        return n + kIdentitySignatureSize;
    }
    if (!relayKey.empty())
        n = relay::appendAccessKeyAuth(out.data(), n, relayKey);
    return n;
}

void RelayLink::sendRegistration() {
    const uint64_t now = nowUs();
    if (now - lastDailyCheckUs >= 60'000'000) {
        lastDailyCheckUs = now;
        if (const std::string rotated = passwords.rotateTempIfStale(); !rotated.empty()) {
            remoteflash::log::consoleOnly("access password: %s", rotated.c_str());
            remoteflash::log::event("password", rotated.c_str());
        }
    }
    if (!relayEp || !identity.valid)
        return;
    if (now - lastRegisterUs >= 10'000'000) {
        lastRegisterUs = now;
        uint8_t msg[remoteflash::relay::kRegisterAccountSize + remoteflash::relay::kRegisterProofSize];
        if (const size_t n = writeRegistration(msg))
            sock.send(*relayEp, {msg, n});
    }
    if (masterReady && masterTcp && now - lastTcpRegisterUs >= 10'000'000) {
        lastTcpRegisterUs = now;
        uint8_t msg[remoteflash::relay::kRegisterAccountSize + remoteflash::relay::kRegisterProofSize];
        if (const size_t n = writeRegistration(msg))
            masterTcp->sendRecord({msg, n});
    }
}

void RelayLink::handleRegisterAck(remoteflash::relay::Status status) {
    // Registration replies are advisory until the master transport authenticates them.
    using Status = remoteflash::relay::Status;
    if (lastRegisterStatus == status)
        return;
    switch (status) {
    case Status::IdCollision:
        remoteflash::log::warn("master reported a device ID collision; retrying registration\n");
        break;
    case Status::Unauthorized:
        remoteflash::log::error("master rejected the relay credential; verify the relay key or device enrollment\n");
        remoteflash::log::event("relay", "unauthorized");
        break;
    case Status::IdMismatch:
        remoteflash::log::error("device id is bound to another host identity on the master\n");
        remoteflash::log::event("relay", "id-mismatch");
        break;
    case Status::Ok: remoteflash::log::event("relay", "registered"); break;
    default: return;
    }
    lastRegisterStatus = status;
}

void RelayLink::ensureMasterTcp() {
    if (!relayEp || !identity.valid || masterTcp)
        return;
    const uint64_t now = nowUs();
    if (now < masterRetryUs)
        return;
    auto conn = std::make_shared<TcpConn>();
    masterTcp = conn;
    const Endpoint dest = *relayEp;
    const bool ok = conn->start(
        dest,
        [this, conn] {
            sock.post([this, conn] {
                if (host.shuttingDown())
                    return;
                if (masterTcp != conn)
                    return;
                masterReady = true;
                lastTcpRegisterUs = 0;
                remoteflash::log::info("registered with master over tcp\n");
            });
        },
        [this, conn](const uint8_t* rec, size_t n) {
            std::vector<uint8_t> copy(rec, rec + n);
            sock.post([this, conn, copy = std::move(copy)] {
                if (host.shuttingDown())
                    return;
                if (masterTcp == conn)
                    handleMasterRecord(copy.data(), copy.size(), true);
            });
        },
        [this, conn] {
            sock.post([this, conn] {
                if (host.shuttingDown()) {
                    conn->close();
                    return;
                }
                masterReady = false;
                if (masterTcp == conn)
                    masterTcp.reset();
                conn->close();
                masterRetryUs = nowUs() + 2'000'000;
            });
        });
    if (!ok) {
        masterTcp.reset();
        masterRetryUs = now + 2'000'000;
    }
}

// ------------------------------------------------------------------
// RelayHost: the session side of the relay contract
// ------------------------------------------------------------------
void HostNetwork::forwarderPaired(const uint8_t* token, const uint8_t* mac, const Endpoint& fwd, bool tcp) {
    if (!tcp)
        return;  // the UDP path appears with the client's first forwarded datagram
    // Cap idle TCP candidates without disturbing other clients' active or
    // standby TCP connections.
    constexpr size_t kMaxTcpPaths = 32;
    size_t tcpPaths = 0;
    HostPath* disposableUnenc = nullptr;
    HostPath* disposableStandby = nullptr;
    for (auto& other : paths) {
        if (other->drop || other->kind != HostPath::Kind::Tcp)
            continue;
        ++tcpPaths;
        if (!other->isActive()) {
            if (!other->ch.encrypted && (!disposableUnenc || other->lastValidUs < disposableUnenc->lastValidUs))
                disposableUnenc = other.get();
            if (!disposableStandby || other->lastValidUs < disposableStandby->lastValidUs)
                disposableStandby = other.get();
        }
    }
    if (tcpPaths >= kMaxTcpPaths) {
        HostPath* victim = disposableUnenc ? disposableUnenc : disposableStandby;
        if (!victim)
            return;
        dropPath(*victim, "tcp candidate evicted");
    }
    auto path = std::make_shared<HostPath>();
    path->id = nextPathId++;
    path->kind = HostPath::Kind::Tcp;
    path->udp = fwd;
    path->peerIp = fwd.ip;
    path->createdAtUs = nowUs();
    path->lastValidUs = path->createdAtUs;
    path->binding.assign(token, mac);
    auto conn = std::make_shared<TcpConn>();
    path->tcp = conn;
    paths.push_back(path);
    std::weak_ptr<HostPath> weak = path;
    const bool ok = conn->start(
        fwd,
        [this, weak, conn, fwd] {
            sock.post([this, weak, conn, fwd] {
                if (shuttingDown())
                    return;
                auto p = weak.lock();
                if (!p || p->drop || p->tcp != conn)
                    return;
                sendForwarderBind(*p);
                remoteflash::log::info("tcp candidate %llu bound to forwarder %s\n",
                                       static_cast<unsigned long long>(p->id), fwd.toString().c_str());
            });
        },
        [this, weak](const uint8_t* rec, size_t rn) {
            std::vector<uint8_t> copy(rec, rec + rn);
            sock.post([this, weak, copy = std::move(copy)] {
                if (shuttingDown())
                    return;
                if (auto p = weak.lock(); p && !p->drop)
                    handleSessionRecord(*p, copy.data(), copy.size(), nullptr);
            });
        },
        [this, weak, conn] {
            sock.post([this, weak, conn] {
                if (shuttingDown()) {
                    conn->close();
                    return;
                }
                auto p = weak.lock();
                if (p && !p->drop && p->tcp == conn)
                    dropPath(*p, "tcp connection closed");
                else
                    conn->close();
            });
        });
    if (!ok) {
        path->drop = true;
        remoteflash::log::warn("cannot dial tcp forwarder %s\n", fwd.toString().c_str());
    }
}

bool HostNetwork::udpPathAlive(const Endpoint& forwarder) {
    for (const auto& p : paths)
        if (!p->drop && p->kind == HostPath::Kind::Udp && p->udp == forwarder)
            return true;
    return false;
}

bool HostNetwork::udpForwarderBusy(const Endpoint& forwarder) {
    for (const auto& p : paths)
        if (!p->drop && p->isActive() && p->kind == HostPath::Kind::Udp && p->udp == forwarder)
            return true;
    return false;
}

bool HostNetwork::shuttingDown() const {
    return shutdownRequested.load();
}
