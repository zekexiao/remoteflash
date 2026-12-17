// Candidate table, UDP receive path and the encrypted control channel:
// handshake completion, heartbeats, reliable framing and path liveness.

#include <algorithm>
#include <cstdlib>

#include "decode_backlog.h"
#include "net_session.h"
#include "remoteflash/clock.h"
#include "remoteflash/log.h"

namespace remoteflash {

namespace {

// The host releases a silent client after 3 s (kClientTimeoutUs), so an active
// path that stops authenticating is already gone on the other side. Retrying
// the handshake on that address can never recover a NAT rebinding or an
// interface switch; the session has to go back through the master for a fresh
// token and PeerInfo. Give one in-flight exchange the benefit of the doubt,
// then tear the dead path down.
constexpr uint64_t kActivePathLossUs = 4'000'000;
// Pings run every second. Receiving media while replies stop arriving means
// only the client->host direction is dead; that is just as unusable. Allow a
// few consecutive lost Ping/Pong exchanges on a high-loss link; a truly dead
// direction is already retired by the host's 3 s client timeout.
constexpr uint64_t kHeartbeatLossUs = 10'000'000;

}  // namespace

auto StreamClient::NetSession::makeCandidate(Xport xp) -> std::shared_ptr<Candidate> {
    auto c = std::make_shared<Candidate>();
    c->id = nextCandId++;
    c->kind = xp;
    c->createdAtUs = nowUs();
    c->lastValidUs = c->createdAtUs;
    generateHandshakeKeyPair(c->kp);
    cands.push_back(c);
    return c;
}

// One Hello goes out as its HandshakePart slices. Only the handshake shape -
// the one that carries the KEM key - needs two datagrams; the steady-state
// Hello stays a single small record, so a lost slice only costs one 500 ms
// retry round.
void StreamClient::NetSession::sendHello(Candidate& c, const Hello& h) {
    std::array<uint8_t, kHelloFullSize> body{};
    const size_t n = writeHelloBody(body.data(), h);
    sendHandshakeParts(ControlType::Hello, {body.data(), n}, [&](const HandshakePart& part) { sendMessage(c, part); });
}

bool StreamClient::NetSession::sendRecord(Candidate& c, std::span<const uint8_t> payload) {
    if (c.drop)
        return false;
    return sendControlRecord(c, client.sock_, payload, c.ch.encrypted, !udpPathDead);
}

void StreamClient::NetSession::resetCandidateKeys(Candidate& c) {
    c.ch.reset();
    c.replyAsm.reset();
    c.proofed = false;
    c.validSinceKeys = false;
    c.quality = PathQuality();
    generateHandshakeKeyPair(c.kp);  // fresh handshake epoch
    c.lastHelloUs = 0;
    c.lastPingUs = 0;
    c.lastPongUs = 0;
    c.pingTs = 0;
    c.host.reset();
    c.stagedAllow.reset();
    c.stagedMedia.reset();
    c.stagedApps.clear();
}

void StreamClient::NetSession::closeCandidateTcp(Candidate& c) {
    if (!c.tcp)
        return;
    auto tcp = c.tcp;
    c.tcp.reset();
    runOnLoop([tcp] { tcp->close(); });  // never inline: may run on the tcp loop thread
}

void StreamClient::NetSession::reportVersionMismatch(Candidate& c, uint8_t hostVersion) {
    client.stats.failReason = kSessionFailVersionMismatch;
    const uint64_t now = nowUs();
    if (now - lastVersionErrorUs >= 5'000'000) {
        lastVersionErrorUs = now;
        remoteflash::log::error("protocol version mismatch: host v%u, client v%u - upgrade both endpoints\n",
                                hostVersion, protocolVersion());
    }
    killCandidate(c);
    // A version mismatch cannot resolve by itself: stay failed until the UI
    // surfaces the error and stops the session instead of handshaking again.
    client.run_ = false;
}

void StreamClient::NetSession::killCandidate(Candidate& c) {
    if (c.drop)
        return;
    if (&c == hostKeyPending)
        clearHostKeyPending("candidate dropped");
    remoteflash::log::info("event=candidate_dropped path=%s candidate=%llu\n",
                           clientPathToken(c.kind == Xport::Tcp, c.direct), static_cast<unsigned long long>(c.id));
    c.drop = true;
    if (&c == pending)
        pending = nullptr;
    if (&c == switchTarget) {
        switchTarget = nullptr;
        switchPhase = SwitchPhase::None;
        openPending.reset();
        if (active)
            active->quiet = false;  // the handover died: resume the old path
    }
    if (&c == active)
        deactivateSession("candidate dropped");
    closeCandidateTcp(c);
}

void StreamClient::NetSession::purgeCandidates() {
    for (auto it = cands.begin(); it != cands.end();) {
        if ((*it)->drop)
            it = cands.erase(it);
        else
            ++it;
    }
}

bool StreamClient::NetSession::tcpCandidateLive() {
    for (const auto& c : cands)
        if (c->kind == Xport::Tcp && !c->drop)
            return true;
    return false;
}

bool StreamClient::NetSession::anyUdpProofed() {
    for (const auto& c : cands)
        if (c->kind == Xport::Udp && !c->drop && c->proofed)
            return true;
    return false;
}

void StreamClient::NetSession::handleNetworkChange(uint64_t now) {
    if (const uint64_t gen = client.netChangeGeneration_.load(); gen != netChangeSeen) {
        netChangeSeen = gen;
        netSuspectUntilUs = now + 4'000'000;
        size_t liveCandidates = 0;
        for (const auto& cand : cands)
            if (!cand->drop)
                ++liveCandidates;
        remoteflash::log::info(
            "event=network_change_observed gen=%llu action=reprobe_paths live_candidates=%zu suspect_window_ms=4000 "
            "active_path=%s active_candidate=%llu active_rtt_ms=%.1f active_srtt_ms=%.1f active_jitter_ms=%.1f "
            "active_loss_permille=%u active_score=%d\n",
            static_cast<unsigned long long>(gen), liveCandidates,
            clientPathToken(active ? active->kind == Xport::Tcp : false, active ? active->direct : false),
            static_cast<unsigned long long>(active ? active->id : 0),
            active ? static_cast<double>(std::max<int64_t>(0, client.stats.rttUs.load())) / 1000.0 : 0.0,
            active ? static_cast<double>(active->quality.srttUs()) / 1000.0 : 0.0,
            active ? static_cast<double>(active->quality.jitterUs()) / 1000.0 : 0.0,
            active ? active->quality.lossPermille() : 0, active ? active->quality.score() : 0);
        if (client.relayEnabled_ && !udpPathDead)
            natProbe.start(masterUdp, now);
        // Force a Hello/Ping/Bind from the new source immediately. The paths
        // keep their keys: an authenticated record from the new address
        // rebinds them on the host without a new handshake or session.
        for (auto& cand : cands) {
            Candidate& c = *cand;
            if (c.drop)
                continue;
            c.quality = PathQuality();
            c.lastHelloUs = 0;
            c.lastPingUs = 0;
            c.lastBindUs = 0;
            c.betterSinceUs = 0;
        }
        nextTcpStandbyUs = 0;
    }
}

void StreamClient::NetSession::pumpCandidates(uint64_t now) {
    for (auto& cand : cands) {
        Candidate& c = *cand;
        if (c.drop)
            continue;
        c.quality.tick(now);
        // During a handover the old path goes fully silent: if SwitchPath was
        // lost, the host has to time the old session out before the retried
        // SessionOpen can claim the slot.
        if (c.quiet)
            continue;
        // Un-proved candidates are temporary experiments: retire them. The one
        // waiting for a first-contact fingerprint is exempt - the user may take
        // longer than the TTL, and the handshake stays valid.
        const uint64_t ttl = c.kind == Xport::Tcp ? 10'000'000 : 15'000'000;
        if (!c.proofed && !c.active && &c != hostKeyPending && now - c.createdAtUs > ttl) {
            killCandidate(c);
            continue;
        }
        // A live path that stopped authenticating is already gone on the host
        // (it times a silent client out after 3 s). Prefer a measured standby
        // over a fresh rendezvous: the session moves with SwitchPath, and the
        // master is only consulted when nothing else is alive.
        const bool activeSilent = &c == active && c.ch.encrypted &&
                                  now - c.lastValidUs > (now < netSuspectUntilUs ? 2'000'000 : kActivePathLossUs);
        const bool activeNoPong =
            &c == active && c.proofed && now - c.lastPongUs > (now < netSuspectUntilUs ? 2'000'000 : kHeartbeatLossUs);
        if (activeSilent || activeNoPong) {
            Candidate* standby = bestStandby(now);
            remoteflash::log::warn(
                "event=path_unhealthy path=%s candidate=%llu reason=%s elapsed_ms=%llu rtt_ms=%.1f srtt_ms=%.1f "
                "jitter_ms=%.1f loss_permille=%u quality_score=%d action=%s\n",
                clientPathToken(c.kind == Xport::Tcp, c.direct), static_cast<unsigned long long>(c.id),
                activeSilent ? "no_authenticated_traffic" : "no_heartbeat_reply",
                static_cast<unsigned long long>(((activeSilent ? now - c.lastValidUs : now - c.lastPongUs)) / 1000),
                static_cast<double>(std::max<int64_t>(0, client.stats.rttUs.load())) / 1000.0,
                static_cast<double>(c.quality.srttUs()) / 1000.0, static_cast<double>(c.quality.jitterUs()) / 1000.0,
                c.quality.lossPermille(), c.quality.score(), standby ? "switch_standby" : "discover_new_path");
            if (standby) {
                // Move the session with SwitchPath: the host releases the old
                // slot immediately even if the old path is only half-dead.
                beginSwitch(*standby, activeSilent ? "active path lost" : "heartbeat lost");
            } else {
                killCandidate(c);  // falls back to discovery below
            }
            continue;
        }
        // Keys up but nothing authenticated for 4 s: wrong password, a rotated
        // password, or a dead peer. A standby is retired; the active path ends
        // the epoch locally so a fresh handshake can re-open when the host
        // releases its slot.
        if (c.ch.encrypted && now - c.lastValidUs > 4'000'000) {
            if (&c != active) {
                // Keys up, never authenticated. With a session already live on
                // another path this is just a broken standby; with nothing
                // live it means the credential was rejected (see above).
                if (!c.validSinceKeys && !active)
                    noteUnauthenticatedHandshake();
                killCandidate(c);
                continue;
            }
            if (!c.validSinceKeys && client.stats.failReason.load() == kSessionFailNone)
                client.stats.failReason = kSessionFailAuth;
            deactivateSession("active path stopped authenticating");
            continue;
        }

        // Hellos: handshake, keepalive, codec caps, key-frame requests.
        const bool needKey = (&c == active) && reassembler.needKeyFrame();
        const int64_t rttForKey = client.stats.rttUs.load();
        const uint64_t keyReqIntervalUs =
            static_cast<uint64_t>(std::max<int64_t>(250'000, rttForKey > 0 ? 2 * rttForKey : 250'000));
        const bool wantKeyReq = needKey && now - lastKeyReqSentUs >= keyReqIntervalUs;
        // The first Hello goes out immediately (lastHelloUs starts at 0). A
        // candidate that has not proved yet retries faster for the first few
        // seconds: a lost KeyReply otherwise costs a full 500 ms of connect
        // time. Key frames keep their own RTT-based interval.
        const uint64_t helloIntervalUs = (!c.proofed && now - c.createdAtUs < 3'000'000) ? 200'000 : 500'000;
        if ((c.kind == Xport::Udp || c.tcpBound) && (now - c.lastHelloUs >= helloIntervalUs || wantKeyReq)) {
            Hello h;
            h.flags = kHelloHasLastFrame;  // lastFrameId is always meaningful
            if (const auto last = reassembler.lastDelivered())
                h.lastFrameId = *last;
            // The key is only needed to (re)establish the channel. Sending it
            // every 500 ms would cost two full datagrams a second on a link
            // that is already established.
            if (!c.ch.encrypted) {
                h.flags |= kHelloHasKey;
                h.publicKey = c.kp.publicKey;
            }
            h.codecCaps = client.codecCaps_.load();
            h.natType = natProbe.done() ? static_cast<uint8_t>(natProbe.type()) : 0;
            h.version = protocolVersion();
            if (needKey && (&c == active || (&c == pending && c.ch.encrypted))) {
                h.flags |= kHelloRequestKeyFrame;
                lastKeyReqSentUs = now;
                ++diagKeyRequests;
            }
            sendHello(c, h);
            if (c.kind == Xport::Udp && c.relay && c.binding && c.bindEp && now - c.lastBindUs >= 2'000'000) {
                c.binding.send([&](std::span<const uint8_t> bytes) { client.sock_.send(*c.bindEp, bytes); });
                c.lastBindUs = now;
            }
            c.lastHelloUs = now;
        }
        // Pings: RTT, jitter, loss and the bidirectional key proof, on every
        // live path (the active one and its standbys).
        if (c.ch.encrypted && now - c.lastPingUs >= 1'000'000) {
            c.pingTs = now;
            ++c.pingSeq;
            c.quality.notePingSent(c.pingSeq, now);
            sendMessage(c, Ping{c.pingTs, c.pingSeq, c.txRecords, c.rxRecords});
            c.lastPingUs = now;
            if (&c == active)
                publishPathStats();
        }
    }
    purgeCandidates();
    // IP-direct mode has no rendezvous to rebuild a path from: recreate the
    // single direct candidate so a lost session keeps retrying the host.
    if (!client.idMode_ && !active &&
        std::none_of(cands.begin(), cands.end(), [](const auto& c) { return !c->drop; })) {
        auto c = makeCandidate(Xport::Udp);
        c->udp = hostEp;
        c->direct = true;
    }

    // Keep one TCP path warm while the session runs on UDP: it is the
    // measured comparison for "UDP is bad" and the instant fallback when the
    // UDP path stops delivering.
    if (!std::getenv("REMOTEFLASH_NO_TCP_STANDBY") && tcpPlaneEnabled && !tcpCandidateLive() &&
        now >= nextTcpStandbyUs) {
        nextTcpStandbyUs = now + 15'000'000;
        startTcpLookup();
    }
}

void StreamClient::NetSession::handleUdp(const Endpoint& from, const uint8_t* buf, size_t n) {
    if (n == 0)
        return;
    if (udpPathDead)
        return;
    if (handleRelayDatagram(from, buf, n))
        return;
    if (n < kPacketHeaderSize + 1)
        return;
    // Session datagrams are routed by their source endpoint: the relay
    // candidate owns the forwarder address, the direct candidate the punched
    // host address. They are measured side by side.
    for (auto& cand : cands) {
        Candidate& c = *cand;
        if (c.drop || c.kind != Xport::Udp || c.udp != from)
            continue;
        handleSessionRecord(c, buf, n);
        return;
    }
}

void StreamClient::NetSession::handleSessionRecord(Candidate& c, const uint8_t* buf, size_t n) {
    if (n < kPacketHeaderSize + 1)
        return;
    ByteReader peek({buf, kPacketHeaderSize});
    const PacketHeader ph = readPacketHeader(peek);
    if (!peek.ok())
        return;
    if (ph.channel == Channel::Video)
        handleVideoRecord(c, buf, n);
    else
        dispatchControlRecord(c, buf, n);
}

void StreamClient::NetSession::handleVideoRecord(Candidate& c, const uint8_t* buf, size_t n) {
    if (&c != active || !c.ch.encrypted)
        return;
    const size_t plainLen = c.ch.decrypt(plain, {buf, n});
    if (!plainLen)
        return;
    ByteReader pr({plain, plainLen});
    const auto accepted = c.ch.acceptInner(pr, Channel::Video);
    if (!accepted)
        return;
    const PacketHeader& inner = *accepted;
    c.lastValidUs = nowUs();
    c.validSinceKeys = true;
    unauthenticatedHandshakes = 0;
    if (client.stats.failReason.load() != 0)
        client.stats.failReason = kSessionFailNone;
    const VideoHeader vh = readVideoHeader(pr);
    if (!pr.ok())
        return;
    if (videoSession != inner.session) {
        // The host restarted: its frame ids start over.
        videoSession = inner.session;
        reassembler = Reassembler();
        nextVideoSeq = inner.seq;
    }
    if (inner.seq > nextVideoSeq) {
        const uint64_t gap = inner.seq - nextVideoSeq;
        client.stats.packetsLost += gap;
        feedbackLost += gap;
    }
    nextVideoSeq = std::max(nextVideoSeq, inner.seq + 1);
    dropState = dropState * 1103515245 + 12345;
    if (dropPercent && c.kind == Xport::Udp && int((dropState >> 16) % 100) < dropPercent)
        return;
    ++feedbackReceived;
    client.stats.bytes += static_cast<uint64_t>(n);
    reassembler.push(vh, pr.rest(), nowUs(), complete);
    client.stats.lossEvents = reassembler.lossEvents();
    if (complete.empty())
        return;
    firstFrameSeen = true;
    pathProbe.running = false;  // a frame got through: the path is fine
    {
        std::lock_guard lk(client.queueMutex_);
        if (!detail::queueDecodeBatch(client.queue_, complete)) {
            reassembler.reset();
            ++client.stats.backlogDrops;
        }
    }
    complete.clear();
    client.queueCv_.notify_one();
}

void StreamClient::NetSession::dispatchControlRecord(Candidate& c, const uint8_t* buf, size_t n) {
    ByteReader outer({buf, n});
    const PacketHeader ph = readPacketHeader(outer);
    if (!outer.ok() || ph.channel != Channel::Control)
        return;

    if (!c.ch.encrypted) {
        // Before encryption only a KeyReply is legal. It is sliced like our
        // Hello: the signed form takes two datagrams, the unsigned one a
        // single record.
        if (n < kPacketHeaderSize + 1 + kHandshakePartHeaderSize)
            return;
        ByteReader r(outer.rest());
        if (static_cast<ControlType>(r.get<uint8_t>()) != ControlType::KeyReply)
            return;
        const uint8_t partIndex = r.get<uint8_t>();
        const uint8_t partCount = r.get<uint8_t>();
        if (!r.ok())
            return;
        const auto replyBody = c.replyAsm.push(partIndex, partCount, keyReplyBodySizeForCount(partCount), r.rest());
        if (!replyBody)
            return;
        const auto parsedReply = parseKeyReplyBody(*replyBody);
        if (!parsedReply)
            return;
        const KeyReply& reply = *parsedReply;
        if (reply.version != protocolVersion()) {
            reportVersionMismatch(c, reply.version);
            return;
        }
        // The digest ties the ciphertext to the Hello we just sent: a replayed
        // or made-up reply is dropped before spending a decapsulation on it.
        if (reply.clientKeyHash != handshakeKeyHash(c.kp.publicKey))
            return;
        if (forwardTofu() && (!reply.hasSignature || !c.lookupHostKey || *c.lookupHostKey != reply.identityKey)) {
            client.stats.failReason = kSessionFailBadSignature;
            client.run_ = false;
            return;
        }
        if (expectedHostKey) {
            if (!verifyKeyReply(reply, c.kp.publicKey, expectedHostKey->data())) {
                // A pinned direct host that no longer matches is the
                // reinstalled-or-compromised case the pin exists for; in
                // device-id mode the master key is the anchor and a bad reply
                // is a signature failure.
                const bool pinnedDirect = !client.idMode_ && pinnedHostKey && *pinnedHostKey == *expectedHostKey;
                client.stats.failReason = pinnedDirect ? kSessionFailHostKeyChanged : kSessionFailBadSignature;
                remoteflash::log::warn("client: rejected KeyReply with missing/invalid host signature\n");
                client.run_ = false;  // identity failures end the connection
                return;
            }
            c.verifiedHostKey = expectedHostKey;
        } else if (!client.idMode_ || forwardTofu()) {
            // First direct contact: there is no master and no pin yet, so the
            // reply is verified against the identity key it carries. That only
            // proves the peer holds the private key - a first-contact MITM can
            // present its own - so the session is held until the user compares
            // the fingerprint and pins it.
            if (!reply.hasSignature || !verifyKeyReply(reply, c.kp.publicKey, reply.identityKey.data())) {
                client.stats.failReason = kSessionFailBadSignature;
                remoteflash::log::warn("client: direct host sent a missing/invalid signature\n");
                client.run_ = false;
                return;
            }
            c.verifiedHostKey = reply.identityKey;
            requestHostKeyConfirmation(c, reply.identityKey);
            // Do not derive session keys or send anything encrypted until the
            // user accepts: a first-contact MITM that substituted its own
            // ciphertext knows the KEM secret but must not get an encrypted
            // sample to test passwords against offline.
            return;
        } else {
            // Device-id mode always resolves a key (master or pin). Reaching
            // this point means the lookup was lost: fail closed, never accept
            // an unauthenticated reply.
            client.stats.failReason = kSessionFailBadSignature;
            remoteflash::log::warn("client: KeyReply arrived before the master supplied a host key\n");
            client.run_ = false;
            return;
        }
        CryptoKey shared;
        if (!handshakeDecapsulate(shared, c.kp, reply.ciphertext))
            return;
        if (managed()) {
            SessionGrant grant;
            if (!parseSessionGrant(client.sessionGrantSnapshot(), grant) ||
                grant.host != grantHash(reply.identityKey) || !deriveManagedSessionKeys(c.ch.keys, shared, false))
                return;
            c.grantHandshake = grantHandshakeHash(c.kp.publicKey, reply);
        } else if (!deriveClientSessionKeys(c.ch.keys, shared, credential))
            return;
        c.ch.encrypted = true;
        c.validSinceKeys = false;
        c.lastValidUs = nowUs();
        c.ch.resetStreams();
        remoteflash::log::info("event=channel_encrypted path=%s candidate=%llu\n",
                               clientPathToken(c.kind == Xport::Tcp, c.direct), static_cast<unsigned long long>(c.id));
        return;
    }

    const size_t plainLen = c.ch.decrypt(plain, {buf, n});
    if (!plainLen)
        return;
    ByteReader pr({plain, plainLen});
    if (!c.ch.acceptInner(pr, Channel::Control))
        return;
    ++c.rxRecords;
    c.lastValidUs = nowUs();
    c.validSinceKeys = true;
    unauthenticatedHandshakes = 0;
    if (&c == active && client.stats.failReason.load() != 0)
        client.stats.failReason = kSessionFailNone;

    ByteReader r(pr.rest());
    switch (static_cast<ControlType>(r.get<uint8_t>())) {
    case ControlType::Pong: {
        const Pong p = readPong(r);
        if (!r.ok() || p.seq != c.pingSeq || p.clientTsUs != c.pingTs)
            break;  // only the reply to OUR outstanding ping proves bidirectionality
        const uint64_t t = nowUs();
        const int64_t rtt = static_cast<int64_t>(t - p.clientTsUs);
        c.lastPongUs = t;
        c.quality.notePong(p.seq, static_cast<uint64_t>(std::max<int64_t>(rtt, 0)), t);
        c.quality.noteCounters(c.txRecords, p.hostRxRecords, p.hostTxRecords, c.rxRecords);
        if (&c == active) {
            client.stats.rttUs = rtt;
            publishPathStats();
        }
        ++pongSamples;
        bestRttUs = std::min(bestRttUs, rtt);
        if (rtt <= bestRttUs + std::max<int64_t>(1'000, bestRttUs / 4))
            client.clockOffsetUs_ = static_cast<int64_t>(p.hostTsUs) - static_cast<int64_t>(p.clientTsUs + rtt / 2);
        if (!c.proofed) {
            c.proofed = true;
            remoteflash::log::info(
                "event=path_proved path=%s candidate=%llu rtt_ms=%.1f srtt_ms=%.1f jitter_ms=%.1f "
                "loss_permille=%u quality_score=%d\n",
                clientPathToken(c.kind == Xport::Tcp, c.direct), static_cast<unsigned long long>(c.id),
                static_cast<double>(rtt) / 1000.0, static_cast<double>(c.quality.srttUs()) / 1000.0,
                static_cast<double>(c.quality.jitterUs()) / 1000.0, c.quality.lossPermille(), c.quality.score());
            if (!pending && !active)
                pending = &c;
        }
        if (&c == pending && !openPending)
            openOnPending();
        break;
    }
    case ControlType::Bye: {
        const auto bye = readBye(r);
        if (!r.ok())
            break;
        if (&c == active || (bye.disconnectedByHost && !active && &c == pending)) {
            remoteflash::log::info("event=host_bye disconnected_by_host=%d path=%s candidate=%llu\n",
                                   bye.disconnectedByHost ? 1 : 0, clientPathToken(c.kind == Xport::Tcp, c.direct),
                                   static_cast<unsigned long long>(c.id));
            if (bye.disconnectedByHost)
                client.stats.failReason = kSessionFailDisconnectedByHost;
            if (managed() || bye.disconnectedByHost)
                client.run_ = false;
            resetCandidateKeys(c);
            deactivateSession("host bye");
        }
        break;
    }
    case ControlType::CursorPos: {
        if (&c != active)
            break;
        const CursorPos pos = readCursorPos(r);
        if (!r.ok())
            break;
        client.stats.cursorX = pos.x;
        client.stats.cursorY = pos.y;
        client.stats.cursorVisible = pos.visible != 0;
        client.stats.cursorShape = pos.shape;
        client.stats.cursorReceived = true;
        break;
    }
    case ControlType::ProbeSent: {
        const ProbeSentMsg m = readProbeSent(r);
        if (pathProbe.running && m.id == pathProbe.id)
            pathProbe.sawSent = true;
        break;
    }
    case ControlType::ProbeData: {
        const uint64_t pid = readProbeData(r);
        if (pathProbe.running && pid == pathProbe.id) {
            pathProbe.sawData = true;
            sendMessage(c, ProbeAckMsg{pid});
        }
        break;
    }
    case ControlType::SwitchAck: {
        const SwitchAckMsg a = readSwitchAck(r);
        if (!r.ok() || a.nonce != sessionNonce)
            break;
        if (dropFirstSwitchAck && !droppedSwitchAck) {
            droppedSwitchAck = true;  // test hook: let the 700 ms retry recover
            break;
        }
        if (switchPhase == SwitchPhase::WaitAck && switchTarget == &c) {
            // Accepted means the host released the old slot; ignored means
            // there was no session to release. Both lead to the same open,
            // which the retry timer covers if the slot is still held.
            switchPhase = SwitchPhase::WaitOpen;
            pending = &c;
            openOnPending();
        }
        break;
    }
    case ControlType::ReliableChunk: {
        if (&c != active && &c != pending)
            break;
        uint32_t messageId = 0;
        if (auto message =
                c.ch.receiveChunk(r, nowUs(), [&](std::span<const uint8_t> ack) { sendRecord(c, ack); }, &messageId))
            dispatchReliable(c, *message, messageId);
        break;
    }
    case ControlType::ReliableAck: {
        if (&c != active && &c != pending)
            break;
        if (const auto done = c.ch.receiveAck(r); done && &c == active)
            onReliableAck(*done, nowUs());  // frees a file window slot, keeps write confirmation pending
        break;
    }
    default: break;
    }
}

void StreamClient::NetSession::pumpReliable(Candidate& c, uint64_t now) {
    c.ch.pumpReliable(now, client.stats.rttUs.load(), c.kind == Xport::Udp,
                      [&](std::span<const uint8_t> chunk) { return sendRecord(c, chunk); });
}

}  // namespace remoteflash
