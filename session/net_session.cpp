// Session lifecycle: activation and teardown, path switching/selection, the
// housekeeping cadence that drives every other module, and run().

#include "net_session.h"

#include <algorithm>
#include <chrono>
#include <cstdlib>
#include <thread>
#include <utility>

#include "remoteflash/clock.h"
#include "remoteflash/host_status_state.h"
#include "remoteflash/log.h"
#include "remoteflash/media_info_order.h"
#include "remoteflash/os.h"

namespace remoteflash {

namespace detail {

std::string knownHostsPath(const std::string& stateDir) {
    if (!stateDir.empty())
        return stateDir + "/known_hosts";
#if defined(RF_OS_WINDOWS)
    if (const char* appdata = std::getenv("APPDATA"))
        return std::string(appdata) + "\\remoteflash\\known_hosts";
#endif
    // Android always passes its app files directory through setStateDir(); a
    // missing one means there is no writable pin location, so do not fall back
    // to a bogus path and leave TOFU silently unenforced.
    remoteflash::log::warn("client: no state directory; host identity pins will not persist\n");
    return {};
}

}  // namespace detail

bool StreamClient::NetSession::watchModeNow() const {
    std::lock_guard lk(client.displayMutex_);
    return client.displayWatch_;
}

uint32_t StreamClient::NetSession::modeMaskedAllow(uint32_t allow) const {
    constexpr uint32_t clipBits = kCapClipToHost | kCapClipFromHost | kCapPasteVersioned;
    if (client.fileTransferOnly_.load())
        allow &= ~clipBits;
    if (watchModeNow())
        allow &= ~(kCapKeyPhysical | kCapTextEdit | kCapPointer | clipBits);
    return allow;
}

uint32_t StreamClient::NetSession::computeAllow() {
    uint32_t a = kCapKeyPhysical | kCapTextEdit | kCapPointer | kCapFileUpload | kCapFileBrowse | kCapFileModify;
    if (clipboardOn)
        a |= kCapClipToHost | kCapClipFromHost | kCapPasteVersioned;
    return a;
}

void StreamClient::NetSession::updateEffective() {
    const auto publish = [&](uint32_t allow) {
        std::lock_guard lk(client.clipMutex_);
        client.effectiveAllow_.store(allow);
        if (!(allow & kCapClipFromHost)) {
            client.clipIn_.clear();
            appliedClock = 0;
            appliedOrigin = 0;
            appliedStatus = 0;
            appliedPending = false;
        }
        if (!(allow & kCapClipToHost)) {
            client.clipOut_.clear();
            client.clipPublishClock_.store(0);
        }
    };
    if (!active) {
        client.hostCaps_.store(0);
        client.setDisplayAllowed(false);
        client.setMonitorAllowed(false);
        client.clipFilesSupported_.store(false);
        client.clipHtmlSupported_.store(false);
        client.clipInGate_->store(false, std::memory_order_relaxed);
        client.dropIncomingClipboardFiles();
        publish(0);
        client.clipPngSupported_.store(false);
        return;
    }
    client.hostCaps_.store(active->host.snapshot().caps);
    const AuthzSnapshot local{myCaps, localAllow, localAllowRev};
    const bool png = (myCaps & active->host.snapshot().caps & kCapClipPng) != 0;
    client.clipPngSupported_.store(png);
    const bool clipFiles = (myCaps & active->host.snapshot().caps & kCapClipFiles) != 0;
    client.clipFilesSupported_.store(clipFiles);
    client.clipHtmlSupported_.store((myCaps & active->host.snapshot().caps & kCapClipHtml) != 0);
    const auto effective = remoteflash::effectiveAllow(local, active->host.snapshot());
    const bool clipFilesFrom = clipFiles && (effective & kCapClipFromHost) != 0;
    client.clipInGate_->store(clipFilesFrom, std::memory_order_relaxed);
    if (!clipFilesFrom)
        client.dropIncomingClipboardFiles();
    constexpr auto required = kCapKeyPhysical | kCapPointer;
    const bool displayBlocked = (active->mediaInfoOrder.policyOptions() & kMediaVirtualDisplayBlocked) != 0;
    client.setDisplayAllowed((active->host.snapshot().caps & kCapVirtualDisplay) && !displayBlocked &&
                             (effective & required) == required);
    client.setMonitorAllowed((active->host.snapshot().caps & kCapMonitorSwitch) && (effective & required) == required);
    publish(effective);
}

void StreamClient::NetSession::runOnLoop(std::function<void()> fn) {
    if (udpAlive)
        client.sock_.post(std::move(fn));
    else {
        std::lock_guard lk(taskMutex);
        fallbackTasks.push_back(std::move(fn));
    }
}

void StreamClient::NetSession::noteUnauthenticatedHandshake() {
    // The KeyReply is plaintext and signed, so the host is reachable and speaks
    // our protocol version; only the encrypted records go unanswered. Both
    // sides derive the session keys from the password, so this can only mean
    // the host holds a different one (a typo, or a temporary password that
    // rotated). Give one more handshake the benefit of the doubt for a one-way
    // loss burst, then stop instead of retrying forever: the same password
    // cannot start working, and every attempt spends the host's per-IP auth
    // budget (auth_limiter.h), which also locks out other clients behind the
    // same NAT. The platform layer reports failReason and stops the session.
    if (++unauthenticatedHandshakes < 2 || client.stats.failReason.load() != kSessionFailNone)
        return;
    remoteflash::log::error(
        "client: key exchange completes but the host authenticates nothing; wrong or rotated password\n");
    client.stats.failReason = kSessionFailAuth;
    client.run_ = false;
}

void StreamClient::NetSession::resetSessionEpoch() {
    client.setDisplayAllowed(false);
    client.setMonitorAllowed(false);
    displayAllowTx.reset();
    displayTx.clear();
    {
        std::lock_guard lk(client.runtimeMutex_);
        clearHostStatus(client.runtimeInfo_.hostStatus, client.runtimeInfo_.hostStatusReceivedUs);
    }
    pending = nullptr;
    switchTarget = nullptr;
    switchPhase = SwitchPhase::None;
    lastOpenSentUs = 0;
    openFirstSentUs = 0;
    openPending.reset();
    sessionOpenRequest.clear();
    firstFrameSeen = false;
    pathProbe = {};
    udpMediaStalled = false;
    nextInputSeq = 1;
    nextPointerSeq = 1;
    lastButtonOpSeq = 0;
    configRev = 0;
    cfgSeenGeneration = 0;
    appliedClock = 0;
    appliedPending = false;
    clipClock.reset();
    publishedClipFilesClock = 0;
    publishedClipFiles.clear();
    publishedClipPaths.clear();
    publishedClipFilesValid = false;
    client.dropIncomingClipboardFiles();
    {
        std::lock_guard lk(client.clipMutex_);
        client.clipIn_.clear();
        client.lastLocalClipFilesData_.clear();
        client.lastLocalFileSequence_ = 0;
    }
    {
        std::lock_guard lk(client.clipFilesMutex_);
        client.lastIncomingFilesClock_ = 0;
        client.lastIncomingFiles_.clear();
    }
    {
        std::lock_guard lk(client.resultMutex_);
        client.clipResultOut_.clear();
    }
    configPending.reset();
    configPendingGeneration = 0;
    reassembler = Reassembler();
    videoSession.reset();
    nextVideoSeq = 0;
    resetNetworkDiagnostics(nowUs());
}

void StreamClient::NetSession::deactivateSession(const char* why) {
    if (active) {
        remoteflash::log::info(
            "event=session_down reason=%s path=%s candidate=%llu rtt_ms=%.1f srtt_ms=%.1f jitter_ms=%.1f "
            "loss_permille=%u quality_score=%d\n",
            clientDiagToken(why).c_str(), clientPathToken(active->kind == Xport::Tcp, active->direct),
            static_cast<unsigned long long>(active->id),
            static_cast<double>(std::max<int64_t>(0, client.stats.rttUs.load())) / 1000.0,
            static_cast<double>(active->quality.srttUs()) / 1000.0,
            static_cast<double>(active->quality.jitterUs()) / 1000.0, active->quality.lossPermille(),
            active->quality.score());
    } else {
        remoteflash::log::info("event=session_down reason=%s path=none candidate=0\n", clientDiagToken(why).c_str());
    }
    if (active) {
        active->active = false;
        active->quiet = false;
        resetCandidateKeys(*active);  // the old epoch can never resume
    }
    active = nullptr;
    // The transfers themselves are not lost: keep the files open and rebuild
    // their state from the host when the next session activates.
    for (auto& t : transfers_)
        t->onSessionLost(nowUs());
    client.fileBytesDone.store(0);
    resetSessionEpoch();
    client.stats.activated = false;
    client.stats.overTcp = false;
    client.stats.rttUs = -1;
    client.stats.pathKind = -1;
    client.stats.qualityScore = 0;
    client.stats.udpMediaStalled = false;
    {
        std::lock_guard lk(client.runtimeMutex_);
        client.runtimeInfo_.localIp.clear();
        client.runtimeInfo_.remoteIp.clear();
        clearHostStatus(client.runtimeInfo_.hostStatus, client.runtimeInfo_.hostStatusReceivedUs);
        client.lastPublishedPathId_ = 0;
        client.lastPublishedPeer_ = {};
    }
    allowPending.reset();
    localAllow = modeMaskedAllow(computeAllow());
    localAllowRev = 1;
    client.decoderNeedsKey_ = true;
    bestRttUs = std::numeric_limits<int64_t>::max();
    pongSamples = 0;
    // A disconnected session goes back through the master: the pairing token
    // and both NAT mappings from the previous epoch may be gone. Look up
    // immediately; the TCP race restarts after the usual UDP head start.
    udpLookupSentUs = 0;
    udpPairedAtUs = 0;
    tcpLookupNextUs = 0;
    udpNoForwarder = false;
    tcpNoForwarder = false;
    if (udpPathDead) {
        tcpRaceTriggered = true;
        firstLookupUs = nowUs();
    } else {
        tcpRaceTriggered = false;
        firstLookupUs = 0;
    }
    {
        std::lock_guard lk(client.inputMutex_);
        client.opIn_.clear();
    }
    clearHostKeyPending(why);
    updateEffective();
    // A dropped live session goes back through discovery; stage reporting must
    // not keep claiming the old handshake is still running.
    reconnecting = client.run_;
    publishConnectStage();
}

void StreamClient::NetSession::activateSession(Candidate& c) {
    if (!pinnedHostKey && c.verifiedHostKey) {
        pinnedHostKey = c.verifiedHostKey;
        expectedHostKey = pinnedHostKey;
        if (!saveHostKeyPin(knownHosts, client.pinKey_, *pinnedHostKey))
            remoteflash::log::warn("client: cannot persist host key pin for %s\n", client.pinKey_.c_str());
        for (auto& other : cands) {
            if (other->ch.encrypted && other->verifiedHostKey != pinnedHostKey)
                killCandidate(*other);
        }
    }
    if (active && active != &c) {
        auto* old = active;
        old->active = false;
        old->quiet = false;
        // Re-queue the file chunks that were in flight on the old path before
        // its reliable stream is discarded.
        for (auto& t : transfers_)
            t->onPathSwitch(nowUs());
        old->ch.rtx.reset();  // abandoned app traffic; the path stays a standby
        old->clipPngRx.reset();
        old->clipPngTx.reset();
        old->stagedApps.clear();
        // The new epoch restarts input sequencing and authorization. Discard
        // ops queued for the old epoch; the host released its held inputs.
        {
            std::lock_guard lk(client.inputMutex_);
            client.opIn_.clear();
        }
        {
            std::lock_guard lk(client.moveMutex_);
            client.moveDirty_ = false;
        }
        remoteflash::log::info(
            "event=path_moved from_path=%s from_candidate=%llu from_rtt_ms=%.1f from_srtt_ms=%.1f "
            "from_jitter_ms=%.1f from_loss_permille=%u from_score=%d to_path=%s to_candidate=%llu to_score=%d "
            "reason=activation_handover\n",
            clientPathToken(old->kind == Xport::Tcp, old->direct), static_cast<unsigned long long>(old->id),
            static_cast<double>(std::max<int64_t>(0, client.stats.rttUs.load())) / 1000.0,
            static_cast<double>(old->quality.srttUs()) / 1000.0, static_cast<double>(old->quality.jitterUs()) / 1000.0,
            old->quality.lossPermille(), old->quality.score(), clientPathToken(c.kind == Xport::Tcp, c.direct),
            static_cast<unsigned long long>(c.id), c.quality.score());
    }
    active = &c;
    {
        std::lock_guard lk(client.mediaMutex_);
        client.mediaInfo_ = c.stagedMedia;
        c.stagedMedia.reset();
    }
    c.active = true;
    c.quiet = false;
    for (auto& t : transfers_)
        t->onSessionActive(nowUs());  // a reconnect gets a fresh progress window
    reconnecting = false;
    if (switchTarget == &c)
        lastSwitchUs = nowUs();
    resetSessionEpoch();
    client.stats.activated = true;
    client.stats.overTcp = c.kind == Xport::Tcp;
    client.stats.failReason = kSessionFailNone;
    unauthenticatedHandshakes = 0;
    activatedAtUs = nowUs();
    feedbackReceived = feedbackLost = 0;
    feedbackLossBase = reassembler.lossEvents();
    // A staged AllowUpdate may already have arrived in the activation
    // burst window; fold it in before publishing our own.
    if (c.stagedAllow) {
        bool reset = false;
        c.host.applyUpdate(c.stagedAllow->revision, c.stagedAllow->allow, reset);
        c.stagedAllow.reset();
    }
    // The host snapshot is installed now, so this is the first moment the
    // effective permission set is knowable. Subsequent host AllowUpdates
    // republish the intersection when the policy changes online. SessionOpen
    // already carried the current mode's allowed bits, including the file
    // browser bits; a mode change during activation still needs a revision.
    const auto initialAllow = localAllow;
    watchModeApplied = watchModeNow();
    fileOnlyApplied = client.fileTransferOnly_.load();
    localAllow = modeMaskedAllow(computeAllow());
    if (initialAllow != localAllow) {
        ++localAllowRev;
        uint8_t m[24];
        const size_t n = buildAllowUpdate(m, localAllowRev, localAllow);
        if (n)
            allowPending = std::vector<uint8_t>(m, m + n);
    } else {
        allowPending.reset();
    }
    updateEffective();
    replayStaged(c);
    client.decoderNeedsKey_ = true;
    publishPathStats();
    publishConnectStage();
    remoteflash::log::info(
        "event=session_activated path=%s candidate=%llu rtt_ms=%.1f srtt_ms=%.1f jitter_ms=%.1f "
        "loss_permille=%u quality_score=%d\n",
        clientPathToken(c.kind == Xport::Tcp, c.direct), static_cast<unsigned long long>(c.id),
        static_cast<double>(std::max<int64_t>(0, client.stats.rttUs.load())) / 1000.0,
        static_cast<double>(c.quality.srttUs()) / 1000.0, static_cast<double>(c.quality.jitterUs()) / 1000.0,
        c.quality.lossPermille(), c.quality.score());
    // Other proofed paths stay as standbys: they are the candidates a quality
    // switch or a network change picks from. Unproved candidates age out.
    // Media config is re-published by the housekeeping pump on the first
    // tick: cfgSeenGeneration was reset, so it cannot be stale.
}

size_t StreamClient::NetSession::managedOpen(Candidate& c, std::span<uint8_t> out, const SessionGrantBytes& grant) {
    const SessionOpenMsg request{myCaps, localAllow, sessionNonce};
    GrantProof proof{};
    return signGrantProof(proof, grant, request, c.grantHandshake, client.managedController_.sk)
               ? buildManagedOpen(out, request, grant, proof)
               : 0;
}

void StreamClient::NetSession::pumpManagedLease() {
    if (!managed() || !active)
        return;
    const auto ticket = client.sessionGrantSnapshot();
    SessionGrant previous, next;
    if (!parseSessionGrant(ticket, next) || !parseSessionGrant(managedGrant, previous) || previous.jti != next.jti ||
        previous.actor != next.actor || previous.controller != next.controller ||
        previous.permissions != next.permissions || next.expires <= previous.expires)
        return;
    SessionGrantBytes bytes{};
    std::copy(ticket.begin(), ticket.end(), bytes.begin());
    std::array<uint8_t, kManagedOpenSize> message{};
    const size_t n = managedOpen(*active, message, bytes);
    if (n && active->ch.rtx.queue(std::span(message).first(n)))
        managedGrant = bytes;
}

void StreamClient::NetSession::openOnPending() {
    if (!pending || !pending->ch.encrypted)
        return;
    // First direct contact: no SessionOpen until the user accepts the host
    // fingerprint. The handshake stays alive on Pings, so the prompt has no
    // deadline of its own.
    if (hostKeyPending)
        return;
    // Every SessionOpen starts a fresh authorization epoch: revision 1 with
    // the current local allow. The bytes are kept for retries - the host
    // treats a different request from the same candidate as an error.
    if (sessionOpenRequest.empty()) {
        localAllow = modeMaskedAllow(computeAllow());
        localAllowRev = 1;
        uint8_t m[kManagedOpenSize];
        size_t mn = 0;
        if (managed()) {
            const auto grant = client.sessionGrantSnapshot();
            if (grant.size() != managedGrant.size())
                return;
            SessionGrant next, previous;
            if (!parseSessionGrant(grant, next))
                return;
            if (active && (!parseSessionGrant(managedGrant, previous) || previous.jti != next.jti ||
                           previous.actor != next.actor || previous.controller != next.controller ||
                           previous.permissions != next.permissions || previous.expires > next.expires))
                return;
            std::copy(grant.begin(), grant.end(), managedGrant.begin());
            mn = managedOpen(*pending, m, managedGrant);
        } else {
            mn = buildSessionOpen(m, myCaps, localAllow, sessionNonce);
        }
        if (!mn)
            return;
        sessionOpenRequest.assign(m, m + mn);
    }
    openPending = sessionOpenRequest;
    const uint64_t now = nowUs();
    if (openFirstSentUs == 0)
        openFirstSentUs = now;
    lastOpenSentUs = now;
}

void StreamClient::NetSession::requestHostKeyConfirmation(Candidate& c, const std::array<uint8_t, 32>& key) {
    if (hostKeyPending == &c) {
        // The host repeats the same KeyReply until encrypted traffic arrives.
        // Keep the prompt and any decision the user already made; only a
        // changed key on the same candidate starts a new question.
        if (hostKeyCandidate == key)
            return;
        hostKeyCandidate = key;
    } else if (hostKeyPending) {
        // A prompt is already up for this target. A second candidate must
        // present the same identity; anything else is a competing host.
        if (hostKeyCandidate != key)
            killCandidate(c);
        return;
    } else {
        hostKeyPending = &c;
        hostKeyCandidate = key;
    }
    client.hostKeyDecision_ = 0;
    StreamClient::HostKeyPrompt prompt;
    prompt.target = forwardTofu() ? client.relaySpec_ + " #" + client.deviceId_
                                  : client.hostName_ + ":" + std::to_string(client.hostPort_);
    prompt.fingerprint = formatFingerprint(hostKeyCandidate);
    client.setHostKeyPrompt(std::move(prompt));
    remoteflash::log::info("client: first connection to %s awaits host key confirmation\n", client.pinKey_.c_str());
}

void StreamClient::NetSession::pollHostKeyDecision(uint64_t now) {
    if (!hostKeyPending)
        return;
    const int decision = client.hostKeyDecision_.exchange(0);
    if (decision == 0)
        return;
    Candidate* c = hostKeyPending;
    hostKeyPending = nullptr;
    client.clearHostKeyPrompt();
    if (decision < 0) {
        remoteflash::log::warn("client: host key fingerprint rejected, not connecting\n");
        client.stats.failReason = kSessionFailHostKeyRejected;
        client.run_ = false;
        return;
    }
    pinnedHostKey = hostKeyCandidate;
    expectedHostKey = pinnedHostKey;
    if (!saveHostKeyPin(knownHosts, client.pinKey_, *pinnedHostKey))
        remoteflash::log::warn("client: cannot persist host key pin for %s\n", client.pinKey_.c_str());
    remoteflash::log::info("client: host key accepted for %s\n", client.pinKey_.c_str());
    // The handshake was held before key derivation, so ask the host for a
    // fresh KeyReply now instead of waiting for the next 500 ms Hello. The
    // unproved-candidate TTL restarts too: the user may have taken longer than
    // the 15 s window while the prompt was open.
    if (c && !c->drop) {
        c->createdAtUs = now;
        c->lastHelloUs = 0;
    }
    // The path may have said its Pongs while the prompt was open; resume the
    // single SessionOpen now that the identity is trusted.
    if (c && !c->drop && c == pending && !active && c->ch.encrypted)
        openOnPending();
}

void StreamClient::NetSession::clearHostKeyPending(const char* why) {
    if (!hostKeyPending)
        return;
    hostKeyPending = nullptr;
    client.hostKeyDecision_ = 0;
    client.clearHostKeyPrompt();
    remoteflash::log::info("client: host key confirmation cleared (%s)\n", why);
}

// The best live path other than the active one, by measured score. Only paths
// that answered recently and can actually carry the session qualify.
StreamClient::NetSession::Candidate* StreamClient::NetSession::bestStandby(uint64_t now) {
    Candidate* best = nullptr;
    int bestScore = 0;
    for (auto& cand : cands) {
        Candidate& c = *cand;
        if (c.drop || &c == active || !c.proofed || !c.ch.encrypted)
            continue;
        if (c.cooldownUntilUs > now || !c.quality.usable(now) || c.quality.pongCount() < 3)
            continue;
        const int score = rankedPathScore(c.quality.score(), c.direct, c.kind == Xport::Tcp);
        if (!best || score > bestScore) {
            best = &c;
            bestScore = score;
        }
    }
    return best;
}

void StreamClient::NetSession::beginSwitch(Candidate& target, const char* why) {
    if (switchPhase != SwitchPhase::None || target.drop || !target.proofed || !target.ch.encrypted)
        return;
    if (&target == active)
        return;
    const uint64_t now = nowUs();
    switchTarget = &target;
    switchStartedUs = now;
    sessionOpenRequest.clear();  // new epoch: build with the current allow
    openFirstSentUs = 0;
    if (active)
        active->quiet = true;  // no app traffic while the session is in flight
    if (!active || managed()) {
        // ManagedOpen proves possession against the target KEM transcript.
        // The host replaces the same nonce/JTI only after checking actor,
        // controller, permissions and the remaining lease. A bare SwitchPath
        // cannot authorize a managed handover.
        // Nothing to release: the host slot is free (or will time out) and the
        // SessionOpen retry below covers the race.
        switchPhase = SwitchPhase::WaitOpen;
        pending = &target;
        openOnPending();
        remoteflash::log::info("event=path_open path=%s candidate=%llu reason=%s rtt_ms=%.1f loss_permille=%u\n",
                               clientPathToken(target.kind == Xport::Tcp, target.direct),
                               static_cast<unsigned long long>(target.id), clientDiagToken(why).c_str(),
                               static_cast<double>(target.quality.srttUs()) / 1000.0, target.quality.lossPermille());
        return;
    }
    switchPhase = SwitchPhase::WaitAck;
    remoteflash::log::info(
        "event=path_switch from_path=%s from_candidate=%llu from_rtt_ms=%.1f from_srtt_ms=%.1f from_jitter_ms=%.1f "
        "from_loss_permille=%u from_score=%d to_path=%s to_candidate=%llu to_rtt_ms=%.1f to_srtt_ms=%.1f "
        "to_jitter_ms=%.1f to_loss_permille=%u to_score=%d reason=%s\n",
        clientPathToken(active ? active->kind == Xport::Tcp : false, active ? active->direct : false),
        static_cast<unsigned long long>(active ? active->id : 0),
        active ? static_cast<double>(std::max<int64_t>(0, client.stats.rttUs.load())) / 1000.0 : 0.0,
        active ? static_cast<double>(active->quality.srttUs()) / 1000.0 : 0.0,
        active ? static_cast<double>(active->quality.jitterUs()) / 1000.0 : 0.0,
        active ? active->quality.lossPermille() : 0, active ? active->quality.score() : 0,
        clientPathToken(target.kind == Xport::Tcp, target.direct), static_cast<unsigned long long>(target.id),
        static_cast<double>(target.quality.srttUs()) / 1000.0, static_cast<double>(target.quality.srttUs()) / 1000.0,
        static_cast<double>(target.quality.jitterUs()) / 1000.0, target.quality.lossPermille(), target.quality.score(),
        clientDiagToken(why).c_str());
    sendMessage(target, SwitchPathMsg{sessionNonce});
}

void StreamClient::NetSession::cancelSwitch(const char* why) {
    if (switchPhase == SwitchPhase::None)
        return;
    remoteflash::log::warn("event=path_switch_cancelled reason=%s target_path=%s target_candidate=%llu\n",
                           clientDiagToken(why).c_str(),
                           clientPathToken(switchTarget ? switchTarget->kind == Xport::Tcp : false,
                                           switchTarget ? switchTarget->direct : false),
                           static_cast<unsigned long long>(switchTarget ? switchTarget->id : 0));
    if (switchTarget)
        switchTarget->cooldownUntilUs = nowUs() + 15'000'000;
    if (pending == switchTarget)
        pending = nullptr;
    openPending.reset();
    sessionOpenRequest.clear();
    openFirstSentUs = 0;
    switchTarget = nullptr;
    switchPhase = SwitchPhase::None;
    if (active)
        active->quiet = false;  // resume the session on the old path
}

// Full-load UDP delivery failed: keep the session but make the live UDP path
// look unusable so the next selection prefers a TCP standby (or starts looking
// for one).
void StreamClient::NetSession::requestTcpFailover(const char* why) {
    remoteflash::log::warn(
        "event=path_failover from_path=%s to_path=tcp reason=%s action=prefer_tcp probe_fail_rounds=%d\n",
        clientPathToken(active ? active->kind == Xport::Tcp : false, active ? active->direct : false),
        clientDiagToken(why).c_str(), pathProbe.fullFailRounds);
    udpMediaStalled = true;
    nextTcpStandbyUs = 0;  // start a lookup on this tick
}

void StreamClient::NetSession::publishPathStats() {
    if (!active)
        return;
    client.stats.pathKind = active->kind == Xport::Tcp ? 2 : (active->direct ? 1 : 0);
    client.stats.qualityScore = active->quality.score();
    client.stats.pathLossPermille = active->quality.lossPermille();
    client.stats.jitterUs = active->quality.jitterUs();
    client.stats.udpMediaStalled = udpMediaStalled;
    if (active->udp.ip != 0 &&
        (active->id != client.lastPublishedPathId_ || !(active->udp == client.lastPublishedPeer_))) {
        const Endpoint peer = active->udp;
        std::string remoteIp = peer.ipString();
        std::string localIp;
        if (active->kind == Xport::Tcp && active->tcp)
            localIp = active->tcp->localIp();
        if (localIp.empty())
            localIp = Endpoint::localIpFor(peer);
        std::lock_guard lk(client.runtimeMutex_);
        client.lastPublishedPathId_ = active->id;
        client.lastPublishedPeer_ = peer;
        client.runtimeInfo_.remoteIp = std::move(remoteIp);
        clearHostStatus(client.runtimeInfo_.hostStatus, client.runtimeInfo_.hostStatusReceivedUs);
        client.runtimeInfo_.localIp = std::move(localIp);
    }
}

// The control center shows which leg of the connection is in progress. The
// stage is derived from the candidate table instead of being set at every
// transition, so no retry path can leave it stale. Failure wins over progress:
// a rejected password must read as failed, not as a handshake still running.
void StreamClient::NetSession::publishConnectStage() {
    int stage = kConnectProbing;
    const bool noForwarder = tcpNoForwarder || (!udpPathDead && udpNoForwarder);
    if (client.stats.failReason.load() != kSessionFailNone) {
        stage = kConnectFailed;
    } else if (active) {
        stage = kConnectActive;
    } else if (reconnecting) {
        stage = noForwarder                              ? kConnectNoForwarder
                : client.idMode_ && client.relayEnabled_ ? kConnectRendezvous
                                                         : kConnectProbing;
    } else if (pending && pending->ch.encrypted) {
        stage = kConnectActivating;
    } else {
        bool anyKeys = false;
        bool anyCand = false;
        for (const auto& cand : cands) {
            if (cand->drop)
                continue;
            anyCand = true;
            if (cand->ch.encrypted) {
                anyKeys = true;
                break;
            }
        }
        if (anyKeys)
            stage = kConnectHandshaking;
        else if (anyCand || !(client.idMode_ && client.relayEnabled_))
            stage = kConnectProbing;  // candidates exist, or direct mode has no rendezvous
        // A miss on just one plane must not preempt discovery on the other.
        else if (tcpLookupMiss && (udpPathDead || udpLookupMiss))
            stage = kConnectHostUnavailable;
        else if (noForwarder)
            stage = kConnectNoForwarder;
        else
            stage = kConnectRendezvous;  // device-id mode before the first pairing reply
    }
    client.stats.connectStage.store(stage);
}

void StreamClient::NetSession::pumpSwitchTimers(uint64_t now) {
    // The first SessionOpen of an epoch retries quickly: on a fresh path a
    // lost reliable datagram is the common case. After two seconds the retry
    // falls back to the host's session-slot timeout scale.
    const uint64_t openRetryUs = openFirstSentUs != 0 && now - openFirstSentUs < 2'000'000 ? 500'000 : 2'000'000;
    // Path switch handover timers.
    if (switchPhase == SwitchPhase::WaitAck && now - switchStartedUs > 700'000) {
        // The host may have no live session left to release; try the
        // SessionOpen directly and let the host's activation slot decide.
        switchPhase = SwitchPhase::WaitOpen;
        pending = switchTarget;
        openOnPending();
    }
    if (switchPhase == SwitchPhase::WaitOpen && now - lastOpenSentUs > openRetryUs)
        openOnPending();  // the old slot may still be timing out
    if (switchPhase != SwitchPhase::None && now - switchStartedUs > 10'000'000)
        cancelSwitch("no activation on the target path");

    // A pending candidate that never got an answer (slot still held by the
    // previous path) retries without leaving the path.
    if (pending && pending != active && pending->ch.encrypted && switchPhase == SwitchPhase::None &&
        lastOpenSentUs != 0 && now - lastOpenSentUs > openRetryUs)
        openOnPending();

    // Test hook: one deliberate handover after the configured delay.
    if (forceSwitchAfterUs != 0 && !forcedSwitchDone && active && active->ch.encrypted &&
        switchPhase == SwitchPhase::None && now - activatedAtUs > forceSwitchAfterUs) {
        if (Candidate* target = bestStandby(now)) {
            forcedSwitchDone = true;
            beginSwitch(*target, "test hook");
        }
    }
    if (forcedSwitchIndex < forcedSwitchSequence.size() && active && active->ch.encrypted &&
        switchPhase == SwitchPhase::None && now - activatedAtUs > forcedSwitchSequence[forcedSwitchIndex].delayUs) {
        const auto& step = forcedSwitchSequence[forcedSwitchIndex];
        Candidate* target = nullptr;
        if (step.kind == "auto") {
            target = bestStandby(now);
        } else {
            for (auto& cand : cands) {
                Candidate& c = *cand;
                if (c.drop || &c == active || !c.proofed || !c.ch.encrypted || c.cooldownUntilUs > now ||
                    !c.quality.usable(now) || c.quality.pongCount() < 3)
                    continue;
                const bool matches = step.kind == "tcp"      ? c.kind == Xport::Tcp
                                     : step.kind == "direct" ? c.direct
                                     : step.kind == "relay"  ? c.kind == Xport::Udp && !c.direct
                                                             : false;
                if (matches)
                    target = &c;
            }
        }
        if (target) {
            beginSwitch(*target, "test hook sequence");
            ++forcedSwitchIndex;
        }
    }

    // Test hook: a graceful Bye followed by a real reconnect. The host retires
    // the upload state; the next session resumes it from the chunk bitmap.
    if (forceReconnectAfterUs != 0 && !forcedReconnectDone && active && active->ch.encrypted &&
        switchPhase == SwitchPhase::None && now - activatedAtUs > forceReconnectAfterUs) {
        forcedReconnectDone = true;
        for (int i = 0; i < 3; ++i)
            sendMessage(*active, Bye{});
        deactivateSession("test hook reconnect");
        return;
    }

    // Quality-based selection: switch only when a challenger beats the live
    // path by a margin for a stable window, or the live path stopped being
    // usable. The cooldown keeps a flapping link from ping-ponging.
    if (active && active->ch.encrypted && switchPhase == SwitchPhase::None &&
        now - lastSwitchUs > PathChoice::kCooldownUs) {
        Candidate* challenger = bestStandby(now);
        if (challenger) {
            const int current = rankedPathScore(active->quality.score() - (udpMediaStalled ? 500 : 0), active->direct,
                                                active->kind == Xport::Tcp);
            const int challengerScore =
                rankedPathScore(challenger->quality.score(), challenger->direct, challenger->kind == Xport::Tcp);
            if (PathChoice::challengerWins(challengerScore, current, active->quality.usable(now) && !udpMediaStalled)) {
                if (challenger->betterSinceUs == 0)
                    challenger->betterSinceUs = now;
                else if (now - challenger->betterSinceUs >= PathChoice::kStableUs)
                    beginSwitch(*challenger, "better measured path");
            } else {
                challenger->betterSinceUs = 0;
            }
        }
    }
}

void StreamClient::NetSession::pumpPendingOpen(uint64_t now) {
    // The single SessionOpen rides the pending candidate's reliable
    // window before activation. Before `active` exists this is the only
    // business traffic; after a re-handshake the active section covers it.
    if (pending && pending->ch.encrypted && pending != active) {
        Candidate& p = *pending;
        if (openPending && p.ch.rtx.queue(*openPending)) {
            openPending.reset();
            lastOpenSentUs = now;
        }
        pumpReliable(p, now);
    }
}

void StreamClient::NetSession::housekeeping() {
    const uint64_t now = nowUs();

    handleNetworkChange(now);
    publishConnectStage();

    if (client.decoderNeedsKey_.exchange(false)) {
        // Whatever is still queued continues a chain the decoder lost.
        std::lock_guard lk(client.queueMutex_);
        client.queue_.clear();
        reassembler.reset();
    }

    pumpNatProbe(now);

    if (!client.run_)
        return;

    pollHostKeyDecision(now);
    pumpRendezvous(now);
    pumpCandidates(now);
    pumpSwitchTimers(now);
    pumpPendingOpen(now);
    pumpManagedLease();
    pumpActiveSession(now);
    // The transfer table runs after the session pump: the authorization
    // update that carries the file permissions is queued first, so the host
    // sees it before the file traffic that depends on it.
    pumpTransfers(now);
}

void StreamClient::NetSession::run() {
    credential = client.currentSessionCredential();
    if (client.relayEnabled_ && !client.forceRelay_ && !tcpOnly)
        natProbe.start(masterUdp, nowUs());
    {
        std::lock_guard lk(client.cfgMutex_);
        clipboardOn = client.cfgClipboard_;
        clipSeenGeneration = client.cfgClipGeneration_;
    }
    localAllow = modeMaskedAllow(computeAllow());

    // Test hook: REMOTEFLASH_TEST_SEND_FILE=path queues one upload at startup.
    if (const char* testFile = std::getenv("REMOTEFLASH_TEST_SEND_FILE")) {
        std::lock_guard lk(client.fileMutex_);
        client.fileQueue_.push_back(testFile);
    }

    // IP mode: one plain direct candidate from the start. Forced relay needs
    // a device id (the only rendezvous handle), so IP mode is always direct.
    if (!client.idMode_) {
        auto c = makeCandidate(Xport::Udp);
        c->udp = hostEp;
        c->direct = true;
    }
    // Session identity across re-activations, path switches and host restarts
    // (the host keeps upload records keyed by this nonce).
    sessionNonce = client.sessionNonce_;
    if (sessionNonce == 0)
        sessionNonce = 1;
    nextTcpStandbyUs = nowUs() + 5'000'000;

    // ------------------------------------------------------------------
    // Open the UDP socket. Failure is survivable in id mode: the TCP plane
    // drives everything from the parked frame instead.
    // ------------------------------------------------------------------
    client.sock_.setHousekeeping([this] { housekeeping(); }, 2);
    if (!tcpOnly &&
        client.sock_.open(0, [this](const Endpoint& from, const uint8_t* buf, size_t n) { handleUdp(from, buf, n); })) {
        udpAlive = true;
    } else {
        if (!client.idMode_) {
            remoteflash::log::error("client: cannot open udp socket\n");
            client.stats.failReason = kSessionFailSocket;
            client.run_ = false;
            return;
        }
        udpPathDead = true;
        remoteflash::log::warn("client: udp unavailable, tcp-only session for id %s\n", client.deviceId_.c_str());
    }
    // The TCP plane exists to reach UDP-blocked devices: device-id mode over
    // a configured master. Forced relay keeps it available too (still relay).
    tcpPlaneEnabled = client.idMode_ && client.relayEnabled_;
    if (tcpPlaneEnabled && udpPathDead) {
        tcpRaceTriggered = true;  // no udp to race: go straight to tcp
        if (firstLookupUs == 0)
            firstLookupUs = nowUs();
    }
    updateEffective();

    if (udpAlive) {
        // The loop thread runs the networking; this frame only parks. The
        // netLoop frame keeps all the closed-over state alive.
        while (client.run_)
            std::this_thread::sleep_for(std::chrono::milliseconds(50));
    } else {
        // No UDP loop: the parked thread becomes the session thread.
        while (client.run_) {
            std::this_thread::sleep_for(std::chrono::milliseconds(2));
            std::deque<std::function<void()>> todo;
            {
                std::lock_guard lk(taskMutex);
                todo.swap(fallbackTasks);
            }
            for (auto& f : todo)
                f();
            housekeeping();
        }
    }

    // Graceful disconnect: Bye on the activated path so the host tears the
    // session down immediately instead of after its keepalive timeout.
    if (active && active->ch.encrypted) {
        for (int i = 0; i < 3; ++i)
            sendMessage(*active, Bye{});
    }
    // Stop the loop first: TCP callbacks post work into it, and a posted
    // task must not race this teardown for the candidate list.
    if (udpAlive)
        client.sock_.close();
    for (auto& cand : cands) {
        if (cand->tcp) {
            auto conn = cand->tcp;
            cand->tcp.reset();
            conn->close();
        }
    }
    for (auto& job : masterJobs)
        if (job->conn)
            job->conn->close();
}

void StreamClient::netLoop() {
    auto sleepSlices = [&](uint64_t ms) {
        for (uint64_t slept = 0; run_ && slept < ms; slept += 50)
            std::this_thread::sleep_for(std::chrono::milliseconds(std::min<uint64_t>(50, ms - slept)));
    };

    // ------------------------------------------------------------------
    // DNS belongs to the network thread: start() must not block the caller.
    // ------------------------------------------------------------------
    Endpoint hostEp;     // IP-mode direct UDP target
    Endpoint master;
    std::string relayHost;
    if (!idMode_) {
        std::string lastResolveError;
        for (;;) {
            if (!run_)
                return;
            if (const auto ep = Endpoint::resolve(hostName_, hostPort_)) {
                if (ep->ip == 0xFFFFFFFFu) {
                    remoteflash::log::error("client: broadcast discovery was removed; specify a host address\n");
                    while (run_)
                        std::this_thread::sleep_for(std::chrono::milliseconds(50));
                    return;
                }
                hostEp = *ep;
                break;
            }
            if (lastResolveError != hostName_) {
                lastResolveError = hostName_;
                remoteflash::log::error("client: cannot resolve %s:%u\n", hostName_.c_str(), hostPort_);
            }
            sleepSlices(2000);
        }
    }
    if (relayEnabled_) {
        relayHost = relaySpec_;
        uint16_t relayPort = remoteflash::relay::kDefaultPort;
        const auto colon = relayHost.rfind(':');
        const auto bracket = relayHost.find(']');
        const bool portSpecified = colon != std::string::npos &&
                                   (bracket != std::string::npos ? colon > bracket : relayHost.find(':') == colon);
        if (portSpecified) {
            relayPort = static_cast<uint16_t>(std::atoi(relayHost.c_str() + colon + 1));
            relayHost.resize(colon);
        }
        if (bracket != std::string::npos && relayHost.front() == '[')
            relayHost = relayHost.substr(1, bracket - 1);
        master.port = relayPort;
        std::string lastResolveError;
        while (!relayProxy_ && !relayProxyResolver_) {
            if (!run_)
                return;
            if (const auto ep = Endpoint::resolve(relayHost, relayPort)) {
                master = *ep;
                break;
            }
            if (lastResolveError != relayHost) {
                lastResolveError = relayHost;
                remoteflash::log::error("client: cannot resolve master %s\n", relaySpec_.c_str());
            }
            sleepSlices(2000);
        }
    }

    NetSession session(*this, hostEp, master, std::move(relayHost));
    // Resolution is done; id mode starts by asking the master, direct mode by
    // racing the single host candidate. The session refines this on its tick.
    stats.connectStage = idMode_ && relayEnabled_ ? kConnectRendezvous : kConnectProbing;
    session.run();
    setDisplayAllowed(false);
    setMonitorAllowed(false);
}

}  // namespace remoteflash
