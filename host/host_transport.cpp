// UDP receive path: candidate lookup/rebinding, the plaintext handshake and
// the encrypted control channel. Everything above this layer sees decrypted
// control records or complete reliable application messages.

#include <algorithm>

#include "cursor_shape.h"
#include "host_network_impl.h"
#include "remoteflash/clock.h"
#include "remoteflash/log.h"

namespace {

template <typename Update>
void withTarget(ClientState& state, uint64_t sessionId, Update update) {
    std::lock_guard lk(state.m);
    for (auto& target : state.targets) {
        if (target.sessionId == sessionId) {
            update(target);
            return;
        }
    }
}

// The reply that belongs to the Hello this path committed to. The ciphertext
// and the key digest both come from the committed handshake, so resending it
// after a lost datagram cannot hand the client a second, conflicting secret.
remoteflash::KeyReply makeKeyReply(const HostPath& p, const remoteflash::IdentityKey& identity, uint8_t version) {
    remoteflash::KeyReply reply;
    reply.ciphertext = p.ciphertext;
    reply.clientKeyHash = remoteflash::handshakeKeyHash(p.clientPublic);
    reply.version = version;
    remoteflash::signKeyReply(reply, p.clientPublic, identity);
    return reply;
}

}  // namespace

void HostNetwork::sendKeyReply(HostPath& p, const KeyReply& reply) {
    std::array<uint8_t, kKeyReplySignedBodySize> body{};
    const size_t n = writeKeyReplyBody(body.data(), reply);
    sendHandshakeParts(ControlType::KeyReply, {body.data(), n},
                       [&](const HandshakePart& part) { sendMessage(p, part, false); });
}

void HostNetwork::updateHelloMeta(HostPath& p, const Hello& h) {
    p.hello = h;
    p.lastHelloUs = nowUs();
    HostSession* s = sessionForPath(p);
    if (!s)
        return;
    s->media.codecCaps = h.codecCaps;
    std::lock_guard lk(state.m);
    for (auto& t : state.targets) {
        if (t.sessionId == s->id) {
            t.media.codecCaps = h.codecCaps;
            t.clientNatType = h.natType;
            t.lastHelloUs = p.lastHelloUs;
            t.lastFrameId = (h.flags & kHelloHasLastFrame) ? std::optional<uint32_t>(h.lastFrameId) : std::nullopt;
            break;
        }
    }
    if (h.flags & kHelloRequestKeyFrame)
        state.keyRequested = true;
}

bool HostNetwork::allowPrincipalSwap(HostPath& p, uint64_t now) {
    if (now - p.lastPrincipalSwapUs < kPrincipalSwapIntervalUs) {
        // Log at most every five seconds: the source is unauthenticated, so a
        // spammer must not turn this into a log amplification channel.
        if (now - p.lastSwapLogUs >= 5'000'000) {
            p.lastSwapLogUs = now;
            remoteflash::log::warn("path %llu: client re-handshake with a new key throttled\n",
                                   static_cast<unsigned long long>(p.id));
        }
        return false;
    }
    p.lastPrincipalSwapUs = now;
    return true;
}

void HostNetwork::processHello(HostPath& p, const Endpoint* from, const Hello& h) {
    const uint64_t now = nowUs();
    const uint8_t version = managed ? kManagedProtocolVersion : kProtocolVersion;
    // A plaintext Hello without the handshake key is not actionable: the client
    // only drops the key once it considers the channel up, and from then on its
    // Hello rides inside the channel. Ignoring the keyless form keeps an
    // unauthenticated source from steering a half-established path.
    if (!(h.flags & kHelloHasKey))
        return;
    if (from) {
        p.peerIp = from->ip;
        p.udp = *from;
    }
    if (h.version != version) {
        if (now - lastVersionWarnUs >= 5'000'000) {
            lastVersionWarnUs = now;
            remoteflash::log::warn("client protocol version %u unsupported, host speaks %u\n",
                                   static_cast<unsigned>(h.version), version);
        }
        // No ciphertext: the client only reads the version and reports the
        // mismatch instead of failing the decapsulation later.
        KeyReply reply;
        reply.clientKeyHash = handshakeKeyHash(h.publicKey);
        reply.version = version;
        sendKeyReply(p, reply);
        return;
    }
    if (!p.ch.encrypted && p.haveKeys && p.handshakeEstablished && p.clientPublic == h.publicKey) {
        // KeyReply may have been lost; the same handshake still deserves
        // an answer, and there is no new state to derive.
        sendKeyReply(p, makeKeyReply(p, identity, version));
        updateHelloMeta(p, h);
        return;
    }
    if (p.ch.encrypted) {
        if (p.clientPublic == h.publicKey) {
            updateHelloMeta(p, h);
            return;
        }
        // A live encrypted path is never replaced by a plaintext key
        // change; a quiet path may re-handshake after the auth timeout.
        if (now - p.lastValidUs < kPrincipalSwapSilenceUs)
            return;
        if (!allowPrincipalSwap(p, now))
            return;
        resetPathKeys(p);
        if (p.isActive()) {
            withTarget(state, p.sessionId, [](VideoTarget& t) { t.encrypted = false; });
        }
    } else if (p.haveKeys && p.clientPublic != h.publicKey) {
        if (now - p.handshakeStartedUs < kPrincipalSwapSilenceUs)
            return;
        if (!allowPrincipalSwap(p, now))
            return;
        resetPathKeys(p);
    }
    if (!authLimiter.allowHello(p.peerIp, now))
        return;
    if (!p.haveKeys) {
        // Encapsulate once: every password candidate has to be derived from
        // the same ciphertext, otherwise the client only ever decrypts one.
        CryptoKey shared;
        HandshakeCiphertext ciphertext;
        if (!handshakeEncapsulate(ciphertext, shared, h.publicKey))
            return;
        p.handshakeStartedUs = now;
        p.altKeys.clear();
        p.sessionUsedTemp = false;
        p.sessionUsedReconnect = false;
        p.reconnectToken.clear();
        p.tempKeyGen = tempKeyGen;
        bool derived = managed && deriveManagedSessionKeys(p.ch.keys, shared, true);
        if (!managed) {
            for (const auto& candidate : passwords.validPasswords()) {
                SessionKeys ck;
                if (!deriveServerSessionKeys(ck, shared, candidate.value))
                    continue;
                const std::string reconnect = candidate.isReconnect ? candidate.value : std::string();
                if (!derived) {
                    p.ch.keys = ck;
                    p.sessionUsedTemp = candidate.isTemp;
                    p.sessionUsedReconnect = candidate.isReconnect;
                    p.reconnectToken = reconnect;
                    derived = true;
                } else {
                    p.altKeys.push_back({ck, candidate.isTemp, reconnect});
                }
            }
        }
        if (!derived)
            return;
        p.clientPublic = h.publicKey;
        p.ciphertext = ciphertext;
        p.haveKeys = true;
        p.handshakeEstablished = false;
        p.trialsLeft = 3;
        p.ch.resetStreams();
    }
    sendKeyReply(p, makeKeyReply(p, identity, version));
    updateHelloMeta(p, h);
}

void HostNetwork::handleEncrypted(HostPath& p, const Endpoint* from, size_t plainLen) {
    const bool moved = from && p.udp != *from;
    if (moved) {
        ByteReader header({plain, plainLen});
        if (!p.ch.ctrlReplay.wouldAdvance(readPacketHeader(header).seq))
            return;
    }
    ByteReader r({plain, plainLen});
    if (!p.ch.acceptInner(r, Channel::Control))
        return;
    if (moved) {
        p.udp = *from;
        p.peerIp = from->ip;
        if (p.isActive()) {
            if (managed) {
                auto* s = sessionForPath(p);
                if (!s || !configurePolicy(*s))
                    return;
            } else
                withTarget(state, p.sessionId, [&](VideoTarget& t) { t.sink.udp = *from; });
        }
        remoteflash::log::info("path %llu moved to %s (nat rebinding)\n", static_cast<unsigned long long>(p.id),
                               from->toString().c_str());
    }
    ++p.rxRecords;
    p.lastValidUs = nowUs();
    if (p.isActive()) {
        withTarget(state, p.sessionId, [&](VideoTarget& t) {
            if (!t.encrypted) {
                t.encrypted = true;
                t.txKey = p.ch.keys.tx;
            }
        });
    }
    switch (static_cast<ControlType>(r.get<uint8_t>())) {
    case ControlType::Hello: {
        const uint8_t index = r.get<uint8_t>();
        const uint8_t count = r.get<uint8_t>();
        if (!r.ok())
            break;
        // Metadata only; keys are already live, and the key itself is gone
        // from the Hello by now.
        const auto body = p.helloAsm.push(index, count, helloBodySizeForCount(count), r.rest());
        if (!body)
            break;
        if (const auto h = parseHelloBody(*body))
            updateHelloMeta(p, *h);
        break;
    }
    case ControlType::Ping: {
        const Ping ping = readPing(r);
        if (!r.ok())
            break;
        // hostTxRecords counts this Pong as the next record, so the client can
        // compare it against its own receive counter without an off-by-one.
        sendMessage(p, Pong{ping.clientTsUs, nowUs(), ping.seq, p.txRecords + 1, p.rxRecords});
        break;
    }
    case ControlType::SwitchPath: {
        if (managed)
            break;
        const SwitchPathMsg m = readSwitchPath(r);
        if (!r.ok())
            break;
        HostSession* owner = m.nonce != 0 ? sessionForNonce(m.nonce) : nullptr;
        const bool accepted = owner != nullptr;
        if (accepted && owner->activePath != &p) {
            HostPath* old = owner->activePath;
            // Keep the old path alive as a standby so the client can move back
            // if the new one turns out worse. The app epoch restarts with the
            // SessionOpen that follows. Host-local permission switches belong
            // to this session, not the transport path, so hand them over to
            // the next activation of the same nonce.
            if (owner->nonce)
                savedLocalPermissions[owner->nonce] = {owner->localPermissions, owner->localPermissionsRev, nowUs()};
            endSession(*owner, "path switch", /*announce=*/false, /*keepFiles=*/true);
            if (old)
                old->ch.rtx.reset();
            remoteflash::log::info("session handed over to path %llu\n", static_cast<unsigned long long>(p.id));
        }
        sendMessage(p, SwitchAckMsg{m.nonce, static_cast<uint8_t>(accepted ? kSwitchAccepted : kSwitchIgnored)});
        break;
    }
    case ControlType::Bye: {
        readBye(r);
        if (r.ok())
            dropPath(p, "client bye");
        break;
    }
    case ControlType::Feedback: {
        const Feedback f = readFeedback(r);
        if (!r.ok())
            break;
        if (p.isActive()) {
            withTarget(state, p.sessionId, [&](VideoTarget& t) {
                t.feedback = f;
                ++t.feedbackSeq;
            });
        }
        break;
    }
    case ControlType::Nack: {
        const Nack nack = readNack(r);
        if (r.ok() && !inputPaused() && p.kind == HostPath::Kind::Udp) {
            if (HostSession* s = sessionForPath(p)) {
                VideoSink sink;
                sink.udp = p.udp;
                std::shared_ptr<VideoBudget> budget;
                {
                    std::lock_guard lk(state.m);
                    for (const auto& target : state.targets)
                        if (target.sessionId == s->id)
                            budget = target.budget;
                }
                store.retransmit(nack.frameId, nack.fragCount, nack.bitmap, sink, sock, session, *p.videoSeq,
                                 p.ch.keys.tx, s->nackedAtUs, budget);
            }
        }
        break;
    }
    case ControlType::ReliableChunk: {
        // Keep the final reassembly ACK pending while a rate-limited upload
        // waits. The sender's existing reliable window bounds queued data on
        // TCP and UDP. Other message types continue without delay.
        auto* s = managed ? sessionForPath(p) : nullptr;
        if (!s) {
            if (auto complete = p.ch.receiveChunk(r, nowUs(), [&](auto ack) { sendTo(p, ack, true); }))
                dispatchApp(p, *complete);
            break;
        }
        auto copy = r;
        const auto id = copy.get<uint32_t>();
        if (!copy.ok() ||
            std::any_of(s->uploads.begin(), s->uploads.end(), [id](const auto& queued) { return queued.id == id; }))
            break;
        std::array<uint8_t, 32> ack{};
        size_t length = 0;
        auto complete = p.ch.receiveChunk(r, nowUs(), [&](auto bytes) {
            length = bytes.size();
            std::copy(bytes.begin(), bytes.end(), ack.begin());
        });
        if (complete && complete->front() == static_cast<uint8_t>(ReliableApp::FileChunk) &&
            (!s->uploads.empty() || !fileBudget.ready(s->route, true, nowUs()))) {
            if (s->uploads.size() >= 8) {
                terminatePath(p, "upload window exceeded");
                break;
            }
            s->uploads.push_back({id, std::move(*complete), {ack.begin(), ack.begin() + length}});
            break;
        }
        if (length)
            sendTo(p, {ack.data(), length}, true);
        if (complete)
            dispatchApp(p, *complete);
        break;
    }
    case ControlType::ReliableAck: p.ch.receiveAck(r); break;
    case ControlType::PointerMove: {
        const PointerMoveMsg move = readPointerMove(r);
        if (r.ok())
            handlePointerMove(p, move);
        break;
    }
    case ControlType::ProbeRequest: {
        const ProbeRequestMsg req = readProbeRequest(r);
        if (!r.ok() || !p.isActive() || p.kind != HostPath::Kind::Udp)
            break;
        uint8_t payload[kMaxDatagram];
        const size_t full = writeProbeData({payload, sizeof(payload)}, req.id);
        if (full && sendTo(p, {payload, full}, true))
            sendMessage(p, ProbeSentMsg{req.id});
        break;
    }
    default: break;
    }
}

void HostNetwork::handleSessionRecord(HostPath& p, const uint8_t* data, size_t n, const Endpoint* from) {
    if (p.drop || n < kPacketHeaderSize + 1)
        return;
    ByteReader peek({data, kPacketHeaderSize});
    const PacketHeader ph = readPacketHeader(peek);
    if (!peek.ok() || ph.channel != Channel::Control)
        return;  // v3: no video from the client
    const auto plaintextHello = [&]() -> bool {
        if (n < kPacketHeaderSize + 1 + kHandshakePartHeaderSize || n > kHandshakePartDatagramSize)
            return false;
        ByteReader r({data + kPacketHeaderSize, n - kPacketHeaderSize});
        if (static_cast<ControlType>(r.get<uint8_t>()) != ControlType::Hello)
            return false;
        const uint8_t index = r.get<uint8_t>();
        const uint8_t count = r.get<uint8_t>();
        if (!r.ok())
            return false;
        if (count == 0 || count > 2 || index >= count)
            return false;
        const size_t total = helloBodySizeForCount(count);
        if (handshakeSliceLength(index, total) == 0 || r.rest().size() != handshakeSliceLength(index, total))
            return false;
        const auto body = p.helloAsm.push(index, count, total, r.rest());
        if (!body)
            return true;
        if (const auto h = parseHelloBody(*body))
            processHello(p, from, *h);
        return true;
    };
    if (!p.ch.encrypted && plaintextHello())
        return;
    if (!p.haveKeys)
        return;
    const uint64_t now = nowUs();
    if (authLimiter.blocked(p.peerIp, now))
        return;
    size_t plainLen = p.ch.decrypt(plain, {data, n});
    if (!plainLen && !p.altKeys.empty()) {
        for (const auto& alt : p.altKeys) {
            const size_t altLen = decryptDatagram(plain, {data, n}, alt.keys.rx);
            if (altLen) {
                p.ch.keys = alt.keys;
                p.sessionUsedTemp = alt.isTemp;
                p.sessionUsedReconnect = !alt.isTemp && !alt.reconnectToken.empty();
                p.reconnectToken = alt.reconnectToken;
                plainLen = altLen;
                break;
            }
        }
    }
    if (!plainLen) {
        // A re-handshake after the client dropped its keys arrives as a
        // plaintext Hello; accept it only once the old ciphertext path is
        // clearly dead, so stray traffic cannot reset a live session.
        if (p.ch.encrypted && now - p.lastValidUs >= kPrincipalSwapSilenceUs && plaintextHello())
            return;
        if (!p.handshakeEstablished) {
            --p.trialsLeft;
            if (const uint32_t secs = authLimiter.onFailure(p.peerIp, now); secs > 0)
                remoteflash::log::warn("authentication failures from 0x%08x: handshakes blocked for %u s\n", p.peerIp,
                                       secs);
            if (p.trialsLeft <= 0)
                resetPathKeys(p);
        }
        return;
    }
    if (!p.handshakeEstablished) {
        p.handshakeEstablished = true;
        authLimiter.onSuccess(p.peerIp);
    }
    p.ch.encrypted = true;
    handleEncrypted(p, from, plainLen);
}

void HostNetwork::handleUdp(const Endpoint& from, const uint8_t* data, size_t n) {
    if (relay.consumeProbe(from, data, n))
        return;
    if (relay.consumeControl(from, data, n))
        return;
    if (relay.blockedSource(from))
        return;
    if (n < kPacketHeaderSize + 1)
        return;
    HostPath* p = pathForSource(from);
    if (!p)
        p = rebindPath(from, data, n);
    if (!p)
        p = createUdpPath(from);
    if (!p)
        return;
    handleSessionRecord(*p, data, n, &from);
}

HostPath* HostNetwork::pathForSource(const Endpoint& from) {
    for (auto& p : paths)
        if (!p->drop && p->kind == HostPath::Kind::Udp && p->udp == from)
            return p.get();
    return nullptr;
}

// An authenticated record from an unknown source is a NAT rebinding or an
// interface switch. Find the existing path by its AEAD tag. The receive path
// moves the address only after accepting a new sequence number.
HostPath* HostNetwork::rebindPath(const Endpoint& from, const uint8_t* data, size_t n) {
    if (n < kPacketHeaderSize + kAeadTagSize + 1)
        return nullptr;
    for (auto& sp : paths) {
        HostPath& p = *sp;
        if (p.drop || p.kind != HostPath::Kind::Udp || !p.haveKeys || !p.udp.ip || p.udp == from)
            continue;
        if (!decryptDatagram(plain, {data, n}, p.ch.keys.rx))
            continue;
        return &p;
    }
    return nullptr;
}

HostPath* HostNetwork::createUdpPath(const Endpoint& from) {
    constexpr size_t kMaxUdpPaths = 32;
    size_t udpPaths = 0;
    HostPath* disposable = nullptr;
    for (auto& sp : paths) {
        if (sp->drop || sp->kind != HostPath::Kind::Udp)
            continue;
        ++udpPaths;
        // Only an unauthenticated candidate may be evicted: replacing a live
        // encrypted standby would let a spoofed source degrade the client.
        if (!sp->isActive() && !sp->ch.encrypted && (!disposable || sp->lastValidUs < disposable->lastValidUs))
            disposable = sp.get();
    }
    if (udpPaths >= kMaxUdpPaths) {
        if (!disposable)
            return nullptr;
        dropPath(*disposable, "handshake slot evicted");
    }
    auto p = std::make_shared<HostPath>();
    p->id = nextPathId++;
    p->kind = HostPath::Kind::Udp;
    p->udp = from;
    p->peerIp = from.ip;
    p->createdAtUs = nowUs();
    p->lastValidUs = p->createdAtUs;
    paths.push_back(p);
    return p.get();
}

void HostNetwork::pollCursor() {
    if (sessions.empty())
        return;
    const uint64_t now = nowUs();
    if (now - lastCursorPollUs < 33'000)
        return;
    lastCursorPollUs = now;
    CursorSample pt;
    if (!sampleCursor(pt))
        return;
    const CursorPos pos = cursorPosition(pt, monRect);
    const bool changed = pos.x != lastCursorX || pos.y != lastCursorY || pos.visible != lastCursorVisible ||
                         pos.shape != lastCursorShape;
    const bool periodic = now - lastCursorSendUs >= 500'000;
    bool sentAny = false;
    for (auto& s : sessions) {
        if (!s->activePath || !s->activePath->ch.encrypted)
            continue;
        if (!changed && !periodic && s->cursorSent)
            continue;
        if (sendMessage(*s->activePath, pos)) {
            s->cursorSent = true;
            sentAny = true;
        }
    }
    if (sentAny && (changed || periodic)) {
        lastCursorX = pos.x;
        lastCursorY = pos.y;
        lastCursorVisible = pos.visible;
        lastCursorShape = pos.shape;
        lastCursorSendUs = now;
    }
}

void HostNetwork::pumpReliable(HostPath& p, uint64_t now) {
    if (p.drop || !p.haveKeys)
        return;
    p.ch.pumpReliable(now, 0, p.kind == HostPath::Kind::Udp,
                      [&](std::span<const uint8_t> chunk) { return sendTo(p, chunk, true); });
}
