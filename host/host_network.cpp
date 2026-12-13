#include "host_network_impl.h"
#include "platform.h"

#include <algorithm>
#include <future>
#include <utility>

#include "clipboard_sync.h"
#include "desktop.h"
#include "file_receiver.h"
#include "input_inject.h"
#include "remoteflash/clock.h"
#include "remoteflash/log.h"
#include "shared_state.h"

HostNetwork::HostNetwork(UvSocket& sock, uint16_t hostPort, ClientState& state, SendStore& store, uint16_t session,
                         remoteflash::media::DisplayBounds monRect, Passwords& passwords,
                         std::optional<Endpoint> relayEp, std::string deviceId, bool forceRelay, ClipboardState& clip,
                         const HostIdentity& identity, std::string relayKey, std::vector<uint8_t> accountCert,
                         MediaInfoMsg mediaInfo, std::optional<GrantBinding> managedBinding)
    : sock(sock),
      hostPort(hostPort),
      state(state),
      store(store),
      session(session),
      monRect(monRect),
      passwords(passwords),
      clip(clip),
      identity(identity),
      managed(std::move(managedBinding)),
      mediaInfo(mediaInfo),
      relay(sock, *this, identity, std::move(deviceId), std::move(relayEp), forceRelay, std::move(relayKey),
            std::move(accountCert), passwords) {}

uint32_t HostNetwork::effective(const HostSession& s) const {
    if (!s.activePath || (s.grant && nowUs() >= s.leaseDeadlineUs))
        return 0;
    const AuthzSnapshot local{kHostCaps, s.hostAllow, s.hostAllowRev};
    return remoteflash::effectiveAllow(local, s.clientAuthz.snapshot());
}

HostSession* HostNetwork::sessionForPath(const HostPath& p) {
    if (p.sessionId == 0)
        return nullptr;
    return sessionById(p.sessionId);
}

HostSession* HostNetwork::sessionById(uint64_t id) {
    if (id == 0)
        return nullptr;
    for (auto& s : sessions)
        if (s->id == id)
            return s.get();
    return nullptr;
}

HostSession* HostNetwork::sessionForNonce(uint64_t nonce) {
    if (nonce == 0)
        return nullptr;
    for (auto& s : sessions)
        if (s->nonce == nonce)
            return s.get();
    return nullptr;
}

void HostNetwork::syncVideoTarget(const HostSession& s, bool requestKey) {
    if (!s.activePath)
        return;
    const HostPath& p = *s.activePath;
    std::lock_guard lk(state.m);
    VideoTarget* t = nullptr;
    for (auto& entry : state.targets) {
        if (entry.sessionId == s.id) {
            t = &entry;
            break;
        }
    }
    if (!t) {
        state.targets.emplace_back();
        t = &state.targets.back();
        t->sessionId = s.id;
    }
    t->encrypted = p.ch.encrypted;
    t->txKey = p.ch.keys.tx;
    t->videoSeq = p.videoSeq;
    t->sink = {};
    if (p.kind == HostPath::Kind::Tcp)
        t->sink.tcp = p.tcp;
    else
        t->sink.udp = p.udp;
    t->media = s.media;
    t->clientNatType = p.hello.natType;
    t->lastFrameId = (p.hello.flags & kHelloHasLastFrame) ? std::optional<uint32_t>(p.hello.lastFrameId) : std::nullopt;
    t->lastHelloUs = p.lastHelloUs ? p.lastHelloUs : nowUs();
    if (requestKey)
        state.keyRequested = true;
}

void HostNetwork::removeVideoTarget(uint64_t sessionId) {
    std::lock_guard lk(state.m);
    state.targets.erase(std::remove_if(state.targets.begin(), state.targets.end(),
                                       [sessionId](const VideoTarget& t) { return t.sessionId == sessionId; }),
                        state.targets.end());
    if (state.targets.empty())
        state.keyRequested = false;
}

bool HostNetwork::sendTo(HostPath& p, std::span<const uint8_t> payload, bool encrypt) {
    return sendControlRecord(p, sock, payload, encrypt);
}

void HostNetwork::resetPathKeys(HostPath& p) {
    p.haveKeys = false;
    p.handshakeEstablished = false;
    p.clientPublic = {};
    p.ciphertext = {};
    p.helloAsm.reset();
    p.ch.reset();
    p.videoSeq = std::make_shared<std::atomic<uint64_t>>(1);
    p.altKeys.clear();
    p.sessionUsedTemp = false;
    p.tempKeyGen = 0;
    p.stagedAllow.reset();
    p.trialsLeft = 0;
}

void HostNetwork::endSession(HostSession& s, const char* why, bool announce, bool keepFiles) {
    const uint64_t sid = s.id;
#ifdef _WIN32
    revokeDisplay(sid);
#endif
    const uint64_t nonce = s.nonce;
    remoteflash::log::info("session %llu closed (%s)\n", static_cast<unsigned long long>(sid), why);
    injectReleaseAllHeld(sid);
    s.inputPipe.reset();
    s.pendingMove.reset();
    s.lastPointerSeq = 0;
    s.lastConsumedSeq = 0;
    s.pendingApps.clear();
    // Keep upload metadata across a real disconnect: the same client (same
    // SessionOpen nonce) can reconnect and resume from the chunk bitmap. A
    // path switch keeps the handles open and continues on the new path. A
    // client without a nonce has no resume identity, so its uploads are
    // closed and forgotten instead of being kept open for a client that will
    // never come back.
    if (!keepFiles) {
        const UploadOwner owner = uploadOwner(nonce, sid);
        if (owner.bySession)
            closeIncomingFiles(files, owner);
        else
            retireIncomingFiles(files, owner, nowUs());
    }
    // Downloads and directory listings do not survive the session: the
    // handles belong to the path that is going away.
    browser.closeSession(sid);
    s.clientAuthz.reset();
    s.slot.release();
    if (s.activePath) {
        s.activePath->sessionId = 0;
        s.activePath = nullptr;
    }
    removeVideoTarget(sid);

    sessions.erase(std::remove_if(sessions.begin(), sessions.end(), [sid](const auto& ptr) { return ptr->id == sid; }),
                   sessions.end());

    {
        std::lock_guard lk(clip.m);
        clip.incoming.erase(std::remove_if(clip.incoming.begin(), clip.incoming.end(),
                                           [sid](const IncomingClip& c) { return c.sessionId == sid; }),
                            clip.incoming.end());
        clip.results.erase(std::remove_if(clip.results.begin(), clip.results.end(),
                                          [sid](const ClipApplyResult& r) { return r.sessionId == sid; }),
                           clip.results.end());
        if (clip.appliedSessionId == sid) {
            clip.appliedSessionId = 0;
            clip.appliedClock = 0;
            clip.appliedLocalGen = 0;
        }
        if (sessions.empty())
            clip.outgoing.clear();
    }

    remoteflash::log::event("clients", std::to_string(sessions.size()).c_str());
    if (sessions.empty() && announce)
        remoteflash::log::event("state", "listening");
}

void HostNetwork::dropPath(HostPath& p, const char* why) {
    if (p.drop)
        return;
    remoteflash::log::info("path %llu dropped (%s)\n", static_cast<unsigned long long>(p.id), why);
    p.drop = true;
    if (HostSession* s = sessionForPath(p))
        endSession(*s, why);  // candidates never disturb any active session
    if (p.tcp) {
        auto conn = p.tcp;
        p.tcp.reset();
        conn->close();  // always runs on the UDP loop thread
    }
}

void HostNetwork::terminatePath(HostPath& p, const char* why) {
    if (p.ch.encrypted) {
        for (int i = 0; i < 3; ++i)
            sendMessage(p, Bye{});
    }
    dropPath(p, why);
}

bool HostNetwork::activatePath(HostSession& s, HostPath& p, const SessionOpenMsg& request) {
    const bool firstClient = sessions.size() == 1;
    s.activePath = &p;
    p.sessionId = s.id;
    s.clientAuthz.reset();
    const auto verdict = s.clientAuthz.installInitial(request.caps, request.allow);
    if (verdict != NegotiationVerdict::Installed && verdict != NegotiationVerdict::Duplicate) {
        endSession(s, "invalid SessionOpen authorization");
        return false;
    }
    if (p.stagedAllow) {
        bool reset = false;
        s.clientAuthz.applyUpdate(p.stagedAllow->revision, p.stagedAllow->allow, reset);
        p.stagedAllow.reset();
    }
    s.hostAllow = s.grant ? kHostAllow & grantAllow(s.grant->permissions) : kHostAllow;
    s.hostAllowRev = 1;
    s.media.codecCaps = p.hello.codecCaps;
    s.inputPipe.reset();
    s.lastConsumedSeq = 0;
    s.lastPointerSeq = 0;
    s.pendingMove.reset();
    s.clipClock.reset();
    s.clipPngRx.reset();
    s.clipPngTx.reset();
    s.cursorSent = false;
    s.hostStatusDelivery = {};
    syncVideoTarget(s, /*requestKey=*/true);
    const uint32_t eff = effective(s);
    remoteflash::log::info("session %llu activated over %s, effective allow 0x%x (clients: %zu)\n",
                           static_cast<unsigned long long>(s.id), p.kind == HostPath::Kind::Tcp ? "tcp" : "udp", eff,
                           sessions.size());
    remoteflash::log::event("clients", std::to_string(sessions.size()).c_str());
    if (firstClient)
        remoteflash::log::event("state", "connected");
    return true;
}

void HostNetwork::housekeeping() {
    const uint64_t now = nowUs();
    std::erase_if(grantReplay, [now](const auto& entry) { return entry.second <= now; });
    relay.pump(now);
    // Input injection and cursor polling are desktop-scoped: on the
    // lock/UAC desktop this thread has to be attached to it or every
    // SendInput silently lands nowhere. Throttled internally.
    followInputDesktop();
#ifdef _WIN32
    pumpDisplay();
#endif
    if (!displayPaused)
        pollCursor();

    for (auto& p : paths) {
        if (p->drop)
            continue;
        if (p->isActive()) {
            if (const auto* s = sessionForPath(*p); s && s->grant && now >= s->leaseDeadlineUs) {
                terminatePath(*p, "managed session lease expired");
                continue;
            }
            if (now - p->lastValidUs > kClientTimeoutUs) {
                dropPath(*p, "client timed out");
                continue;
            }
        } else if (p->ch.encrypted ? (now - p->lastValidUs > 45'000'000) : (now - p->createdAtUs > 15'000'000)) {
            dropPath(*p, "candidate expired");
            continue;
        }
        pumpReliable(*p, now);
    }

    // Run each session's input pipeline; a fatal gap terminates only that session.
    for (size_t i = 0; i < sessions.size();) {
        const uint64_t sid = sessions[i]->id;
        runInputPipeline(*sessions[i], now);
        if (i < sessions.size() && sessions[i]->id == sid) {
            auto& pending = sessions[i]->pendingApps;
            while (!pending.empty() && now - pending.front().receivedUs > kPendingAppAgeUs)
                pending.pop_front();
            ++i;
        }
    }

    if (now - lastStatusPollUs >= 1'000'000) {
        lastStatusPollUs = now;
        const auto snapshot = systemStatus.snapshot();
        statusRevision = snapshot.first;
        statusSample = snapshot.second;
    }
    // Take a free slot before bulk producers refill the shared eight-message
    // window. A full window is retried next tick, not delayed another second.
    // Each session can occupy only one slot with status, leaving bulk traffic
    // the remaining slots. All sessions use the same cached sample.
    for (auto& s : sessions) {
        auto* p = s->activePath;
        if (!p || p->drop || !p->isActive() || !p->ch.encrypted ||
            (managed && !s->grant) ||
            (s->grant && (!(s->grant->permissions & kGrantView) || now >= s->leaseDeadlineUs)) ||
            !s->hostStatusDelivery.ready(p->ch.rtx, statusRevision))
            continue;
        uint8_t bytes[kHostStatusBodySize + 1];
        const auto size = buildHostStatus(bytes, statusSample);
        if (size)
            s->hostStatusDelivery.queue(p->ch.rtx, statusRevision, {bytes, size});
    }

    pumpClipboard();

    // The file browser advances its listings and downloads here: the work
    // per tick is bounded, so the network loop keeps its latency.
    for (auto& s : sessions) {
        if (!s->activePath || s->activePath->drop)
            continue;
        SessionFileTransport tx(*s->activePath);
        browser.pump(s->id, tx);
    }

    {
        uint64_t currentHostInfoRev = 0;
        {
            std::lock_guard lk(state.m);
            currentHostInfoRev = state.hostInfoRev;
        }
        for (auto& s : sessions) {
            if (s->activePath && !s->activePath->drop && s->sentHostInfoRev != currentHostInfoRev)
                queueHostInfo(*s, *s->activePath);
        }
    }

    if (now - lastClipSweepUs > 5'000'000) {
        lastClipSweepUs = now;
        for (auto& s : sessions) {
            if (s->activePath && !s->activePath->drop)
                s->activePath->ch.rrx.sweep(now);
        }
        constexpr uint64_t kLiveFileTtlUs = 60'000'000;
        constexpr uint64_t kRetiredFileTtlUs = 10ull * 60 * 1000 * 1000;  // reconnect/resume window
        for (auto it = files.begin(); it != files.end();) {
            const uint64_t ttl = it->second.retiredAtUs != 0 ? kRetiredFileTtlUs : kLiveFileTtlUs;
            if (now - it->second.lastTouchedUs > ttl) {
                if (it->second.received == it->second.chunkCount)
                    remoteflash::log::debug("file transfer: %s completion record expired\n",
                                            it->second.displayName.c_str());
                else
                    remoteflash::log::warn(
                        "file transfer: %s incomplete, resume window expired - keeping partial file\n",
                        it->second.displayName.c_str());
                it->second.out.close();
                it = files.erase(it);
            } else {
                ++it;
            }
        }
    }

    paths.erase(std::remove_if(paths.begin(), paths.end(), [](const auto& p) { return p->drop; }), paths.end());
}

void HostNetwork::run() {
    relay.start(nowUs());

    sock.setHousekeeping([this] { housekeeping(); }, 2);

    if (!sock.open(hostPort,
                   [this](const Endpoint& from, const uint8_t* data, size_t n) { handleUdp(from, data, n); })) {
        remoteflash::log::error("cannot bind UDP port %u\n", hostPort);
        g_shared.run = false;
        return;
    }
    remoteflash::log::info("listening on UDP %u\n", hostPort);
    remoteflash::log::event("state", "listening");
    while (g_shared.run)
        remoteflash::host_platform::sleepMs(50);

    // Session state and TcpConn::close() belong to the UDP loop thread. Closing
    // from here raced the housekeeping pass and the posted onClosed tasks,
    // which close the same connections on the loop thread.
    std::promise<void> shutdownDone;
    sock.post([&] {
        shutdownRequested.store(true);
        for (auto& s : sessions) {
            if (s->activePath && s->activePath->ch.encrypted) {
                for (int i = 0; i < 3; ++i)
                    sendMessage(*s->activePath, Bye{});
            }
        }
        relay.shutdown();
        for (auto& p : paths) {
            if (p->tcp) {
                auto conn = p->tcp;
                p->tcp.reset();
                conn->close();
            }
        }
        shutdownDone.set_value();
    });
    shutdownDone.get_future().wait();
    sock.close();
}

void networkThread(UvSocket& sock, uint16_t hostPort, ClientState& state, SendStore& store, uint16_t session,
                   remoteflash::media::DisplayBounds monRect, Passwords& passwords, std::optional<Endpoint> relayEp,
                   std::string deviceId, bool forceRelay, ClipboardState& clip, const HostIdentity& identity,
                   std::string relayKey, std::vector<uint8_t> accountCert, MediaInfoMsg mediaInfo,
                   std::optional<GrantBinding> managed) {
    HostNetwork net(sock, hostPort, state, store, session, monRect, passwords, std::move(relayEp), std::move(deviceId),
                    forceRelay, clip, identity, std::move(relayKey), std::move(accountCert), mediaInfo,
                    std::move(managed));
    net.run();
}
