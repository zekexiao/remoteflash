#include "host_network_impl.h"
#include "session_iteration.h"
#include "platform.h"

#include <algorithm>
#include <future>
#include <utility>

#include "clipboard_sync.h"
#include "desktop.h"
#include "file_access.h"
#include "file_receiver.h"
#include "input_backend.h"
#include "input_inject.h"
#include "remoteflash/clock.h"
#include "remoteflash/log.h"
#include "remoteflash/os.h"
#include "shared_state.h"
#include "common/state_dir.h"
#include "remoteflash/relay_auth.h"

std::filesystem::path clipboardStageDir() {
    std::string base = remoteflash::state::file("clipboard-stage");
    if (base.empty()) {
        std::error_code ec;
        return std::filesystem::temp_directory_path(ec) / "remoteflash-clipboard";
    }
    return nativePath(base);
}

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
      hostDeviceId(std::move(deviceId)),
      managed(std::move(managedBinding)),
      mediaInfo(mediaInfo),
      relay(sock, *this, identity, hostDeviceId, std::move(relayEp), forceRelay, std::move(relayKey),
            std::move(accountCert), passwords) {
    if (input_backend::secureAttentionAvailable())
        hostCaps |= kCapSecureAttention;
    uploadStatePath = remoteflash::state::file("uploads.state");
    if (!loadIncomingFiles(files, uploadStatePath, nowUs()))
        remoteflash::log::warn("file transfer: cannot load persisted upload state\n");
    std::error_code ec;
    std::filesystem::remove_all(clipboardStageDir(), ec);
}

bool HostNetwork::policyAllows(const HostSession& s, uint64_t now) const {
    using P = ResourcePolicy;
    if (!managed)
        return true;
    const auto caps = s.activePath->hello.codecCaps;
    if (fileBudget.failed || failedSerial == policy.serial || !policy.live(relay::authNowSec()) ||
        !policy.has(P::Accept) || !policy.videoEnabled(s.route) || !policy.clientCompatible(mediaInfo, s.route, caps) ||
        (now - s.openedUs) / 1'000'000 >= policy.limits[P::Duration] ||
        (now - s.activityUs) / 1'000'000 >= policy.limits[P::Idle])
        return false;
    // Only Master can select survivors across devices. A positive count
    // is not a local eviction order; zero remains an explicit prohibition.
    return policy.limits[P::Incoming] && policy.limits[P::PerDevice] &&
           (s.route != 2 || (policy.limits[P::RelaySessions] && policy.limits[P::SessionKbps]));
}

void HostNetwork::publishPolicy(HostSession& s) {
    if (!s.activePath)
        return;
    auto& tx = s.activePath->ch.rtx;
    uint8_t buf[1 + std::max(kAllowUpdateBodySize, kMediaInfoBodySize)];
    if (tx.inFlight() > 6)
        return;
    const size_t n = buildAllowUpdate(buf, s.hostAllowRev, s.hostAllow);
    if (!tx.queue({buf, n}))
        return;
    const size_t len = buildMediaInfo(buf, sessionMediaInfo(s));
    if (len && tx.queue({buf, len}))
        s.notifyPolicy = false;
}

unsigned HostNetwork::routeFor(const HostPath& p) const {
    const auto* ip = reinterpret_cast<const unsigned char*>(&p.peerIp);
    const bool local = ip[0] == 10 || ip[0] == 127 || (ip[0] == 192 && ip[1] == 168) ||
                       (ip[0] == 172 && ip[1] >= 16 && ip[1] <= 31) || (ip[0] == 169 && ip[1] == 254);
    return p.kind == HostPath::Kind::Tcp || relay.isForwarder(p.udp) ? 2 : local ? 0 : 1;
}

uint32_t HostNetwork::baseHostAllow(const HostSession& s) const {
    uint32_t allow = kHostAllow;
    if (s.grant)
        allow &= grantAllow(s.grant->permissions);
    if (managed)
        allow &= policy.allow();
    return allow;
}

bool HostNetwork::localDisplayRestricted(const HostSession& s) const {
    if (!host::localVirtualDisplayAllowed(s.localPermissions))
        return true;
    return managed && (!s.grant || !(s.grant->permissions & kGrantView));
}

MediaInfoMsg HostNetwork::sessionMediaInfo(const HostSession& s) const {
    MediaInfoMsg info = policy.media(mediaInfo, s.route);
    if ((hostCaps & kCapVirtualDisplay) && localDisplayRestricted(s))
        info.policyOptions |= kMediaVirtualDisplayBlocked;
    return info;
}

void HostNetwork::revokeUnauthorizedResources(HostSession& s) {
    onInputAuthorizationChanged(s);
#ifdef RF_OS_WINDOWS
    if (!canSwitchDisplay(s))
        revokeDisplay(s.id);
#endif
    if (!canManageMonitors(s))
        revokeMonitor(s.id);
    s.clipPngRx.reset();
    s.clipPngTx.reset();
    if (s.activePath)
        s.activePath->ch.rtx.discardPayloadTag(static_cast<uint8_t>(ReliableApp::ClipUpdate));
    // Re-check authorization before any already queued OS clipboard write:
    // the worker skips it and reports Denied for that version.
    invalidateClipAuth(s);
    const uint32_t eff = effective(s);
    if (!(eff & kCapFileUpload)) {
        const UploadOwner owner = uploadOwner(s.nonce, s.id);
        cancelFileAdmissions(s.id, 0, owner);
        closeUploadBatches(owner, 3);
        closeIncomingFiles(files, owner);
        uploadStateDirty = true;
    }
    if (!(eff & kCapFileBrowse)) {
        if (s.activePath) {
            for (auto tag : {ReliableApp::DirListResult, ReliableApp::FileData, ReliableApp::FileGetMeta})
                s.activePath->ch.rtx.discardPayloadTag(static_cast<uint8_t>(tag));
        }
        cancelFileAdmissions(s.id, 1);
        closeDownloadBatches(s.id, 3);
        browser.closeSession(s.id);
    }
}

bool HostNetwork::configurePolicy(HostSession& s, const ResourcePolicy* previous) {
    auto& p = *s.activePath;
    s.route = routeFor(p);
    if (!policyAllows(s, nowUs())) {
        terminatePath(p, "resource policy denied session");
        return false;
    }
    const auto oldAllow = s.hostAllow;
    uint32_t nextAllow = host::applyLocalPermissions(baseHostAllow(s), s.localPermissions);
    if (!policy.paths[s.route].file)
        nextAllow &= ~kCapFileUpload;
    s.hostAllow = nextAllow;
    if (!s.slot.reply().empty() && oldAllow != s.hostAllow) {
        ++s.hostAllowRev;
        revokeUnauthorizedResources(s);
    }
    if (!s.slot.reply().empty()) {
        using P = ResourcePolicy;
        if (!policy.has(P::Browse) || !policy.has(P::Download) || !policy.paths[s.route].file ||
            !policy.limits[P::DownloadKbps] ||
            (previous && policy.limits[P::FileBytes] < previous->limits[P::FileBytes])) {
            for (auto tag : {ReliableApp::DirListResult, ReliableApp::FileData, ReliableApp::FileGetMeta})
                p.ch.rtx.discardPayloadTag(static_cast<uint8_t>(tag));
            cancelFileAdmissions(s.id, 1);
            closeDownloadBatches(s.id, 3);
            browser.closeSession(s.id);
        }
        p.ch.rtx.discardPayloadTag(static_cast<uint8_t>(ReliableApp::MediaInfo));
        p.ch.rtx.discardPayloadTag(static_cast<uint8_t>(ReliableApp::AllowUpdate));
        s.notifyPolicy = true;
        publishPolicy(s);
    }
    syncVideoTarget(s, true);
    return true;
}

std::optional<bool> HostNetwork::applyPolicy(std::span<const uint8_t> bytes) {
    const auto previous = policy;
    if (!managed)
        return std::nullopt;
    return policy.applyAuthenticated(
        bytes, *managed, relay::authNowSec(), fileBudget.serialFloor, [&](const ResourcePolicy& next) {
            if (fileBudget.failed || (next.serial != previous.serial && !fileBudget.save(next.serial))) {
                fileBudget.failed = true;
                remoteflash::log::error("cannot persist resource policy version\n");
                return false;
            }
            policy = next;
            const auto formats = policy.media(mediaInfo, 0);
            if (!formats.codecCaps || !formats.chromaCaps)
                failedSerial = policy.serial;
            if (previous.flags != policy.flags || previous.paths != policy.paths || previous.limits != policy.limits) {
                for (size_t i = 0; i < sessions.size();) {
                    if (configurePolicy(*sessions[i], &previous))
                        ++i;
                }
                remoteflash::log::info("resource policy %llu installed\n",
                                       static_cast<unsigned long long>(policy.serial));
            }
            return failedSerial != policy.serial;
        });
}

std::optional<bool> HostNetwork::resourcePolicyResult(uint64_t serial, bool timeout) {
    if (serial != policy.serial || failedSerial == serial || !policy.live(relay::authNowSec()))
        return false;
    auto result =
        state.mediaResultAt(!sessions.empty(), timeout || (mediaDeadline && nowUs() >= mediaDeadline), nowUs());
    if (result == false || fileBudget.failed) {
        failedSerial = serial;
        while (!sessions.empty())
            terminatePath(*sessions.back()->activePath, "resource application failed");
        return false;
    }
    return result;
}

uint32_t HostNetwork::effective(const HostSession& s) const {
    if (!s.activePath || (s.grant && (nowUs() >= s.leaseDeadlineUs || !policyAllows(s, nowUs()))))
        return 0;
    const AuthzSnapshot local{hostCaps, s.hostAllow, s.hostAllowRev};
    return remoteflash::effectiveAllow(local, s.clientAuthz.snapshot());
}

void HostNetwork::applyLocalPermission(HostSession& s, uint32_t group, bool enabled) {
    if (!remoteflash::service::validPermissionGroup(group))
        return;
    ++s.localPermissionsRev;
    const uint32_t oldGroups = s.localPermissions;
    const uint32_t nextGroups = enabled ? (oldGroups | group) : (oldGroups & ~group);
    if (nextGroups == oldGroups)
        return;
    const uint32_t oldHostAllow = s.hostAllow;
    const bool oldDisplayRestricted = localDisplayRestricted(s);
    s.localPermissions = nextGroups;
    uint32_t nextAllow = host::applyLocalPermissions(baseHostAllow(s), s.localPermissions);
    if (managed && !policy.paths[s.route].file)
        nextAllow &= ~kCapFileUpload;
    const bool allowChanged = nextAllow != oldHostAllow;
    s.hostAllow = nextAllow;
    if (allowChanged && !s.slot.reply().empty()) {
        ++s.hostAllowRev;
        revokeUnauthorizedResources(s);
    }
    const bool displayRestricted = localDisplayRestricted(s);
    const bool displayChanged = displayRestricted != oldDisplayRestricted;
#ifdef RF_OS_WINDOWS
    if (displayChanged && !canSwitchDisplay(s))
        revokeDisplay(s.id);
#endif
    if (!s.activePath || s.slot.reply().empty() || s.activePath->drop || !s.activePath->ch.encrypted)
        return;
    if (allowChanged || displayChanged) {
        s.activePath->ch.rtx.discardPayloadTag(static_cast<uint8_t>(ReliableApp::AllowUpdate));
        s.activePath->ch.rtx.discardPayloadTag(static_cast<uint8_t>(ReliableApp::MediaInfo));
        s.notifyPolicy = true;
        publishPolicy(s);
    }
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
    if (managed) {
        t->ceiling = policy.ceiling(s.route);
        {
            std::lock_guard budgetLock(t->budget->m);
            t->budget->rate = t->ceiling.video == UINT32_MAX ? UINT64_MAX : uint64_t{t->ceiling.video} * 1000;
        }
        t->policyFlags = policy.flags;
        if (!policy.has(ResourcePolicy::Quality)) {
            t->media.capBitrateMbps = 0;
            t->media.chromaPref = kMediaChromaAuto;
            t->media.codecPref = kMediaCodecAuto;
        }
        if (!policy.has(ResourcePolicy::CustomFps))
            t->media.capFps = 0;
        if (requestKey) {
            ++state.policyGeneration;
            mediaDeadline = nowUs() + 3'000'000;
            std::lock_guard history(store.m);
            store.frames = {};
        }
    }
    t->clientNatType = p.hello.natType;
    t->lastFrameId = (p.hello.flags & kHelloHasLastFrame) ? std::optional<uint32_t>(p.hello.lastFrameId) : std::nullopt;
    t->lastHelloUs = p.lastHelloUs ? p.lastHelloUs : nowUs();
    if (requestKey)
        state.keyRequested = true;
}

void HostNetwork::removeVideoTarget(uint64_t sessionId) {
    std::lock_guard lk(state.m);
    if (managed) {
        ++state.policyGeneration;
        mediaDeadline = nowUs() + 3'000'000;
    }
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
    p.sessionUsedReconnect = false;
    p.reconnectToken.clear();
    p.tempKeyGen = 0;
    p.stagedAllow.reset();
    p.trialsLeft = 0;
}

void HostNetwork::finishGrant(const SessionGrant& grant) {
    if (!ended.end(grant.jti, relay::authNowSec())) {
        remoteflash::log::error("cannot persist ended grant; managed opens disabled\n");
        return;
    }
    relay.grantStatus(grant, false);
}

void HostNetwork::revokeGrant(std::span<const uint8_t> record) {
    SessionGrant target;
    if (!managed || !relay::readRevocation(record, *managed, relay::authNowSec(), target.jti))
        return;
    target.device = managed->device;
    for (auto& s : sessions) {
        if (s->grant && s->grant->jti == target.jti) {
            terminatePath(*s->activePath, "grant revoked by master");
            return;
        }
    }
    // Revocation can precede the first ManagedOpen. Duplicates only resend
    // confirmation, never extend a lease or disturb another controller.
    finishGrant(target);
}

void HostNetwork::endSession(HostSession& s, const char* why, bool announce, bool keepFiles) {
    const auto closingGrant = keepFiles ? std::nullopt : s.grant;
    const uint64_t sid = s.id;
#ifdef RF_OS_WINDOWS
    revokeDisplay(sid);
#endif
    revokeMonitor(sid);
    const uint64_t nonce = s.nonce;
    remoteflash::log::info("session %llu closed (%s)\n", static_cast<unsigned long long>(sid), why);
    invalidateClipAuth(s);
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
        uploadStateDirty = true;
        if (nonce)
            savedLocalPermissions.erase(nonce);
    }
    revokeClipboardFilesForSession(sid, false);
    // Downloads and directory listings do not survive the session: the
    // handles belong to the path that is going away.
    cancelFileAdmissions(sid, 0);
    cancelFileAdmissions(sid, 1);
    closeUploadBatches(uploadOwner(nonce, sid), 3);
    closeDownloadBatches(sid, 3);
    browser.closeSession(sid);
    s.clientAuthz.reset();
    s.slot.release();
    if (s.activePath) {
        s.activePath->sessionId = 0;
        s.activePath = nullptr;
    }
    removeVideoTarget(sid);
    if (closingGrant)
        finishGrant(*closingGrant);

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
    if (p.tcp && !p.tcpCloseDeadlineUs) {
        auto conn = p.tcp;
        p.tcp.reset();
        conn->close();  // always runs on the UDP loop thread
    }
}

void HostNetwork::terminatePath(HostPath& p, const char* why, bool disconnectedByHost) {
    if (p.ch.encrypted) {
        for (int i = 0; i < 3; ++i)
            sendMessage(p, Bye{disconnectedByHost});
        // The client's TCP close confirms it received the terminal Bye. Keep
        // our side open until then: EOF on the relay would close the other leg
        // too, potentially before the forwarded Bye reached the client.
        if (disconnectedByHost && p.tcp)
            p.tcpCloseDeadlineUs = nowUs() + 2'000'000;
    }
    dropPath(p, why);
}

void HostNetwork::pumpLocalDisconnects() {
    std::vector<uint64_t> requests;
    {
        std::lock_guard lk(g_shared.disconnectMutex);
        requests.swap(g_shared.disconnectRequests);
    }
    for (const auto id : requests) {
        auto* s = sessionById(id);
        if (!s || !s->activePath)
            continue;
        if (s->nonce) {
            locallyDisconnected.push_back(s->nonce);
            if (locallyDisconnected.size() > 64)
                locallyDisconnected.pop_front();
        }
        terminatePath(*s->activePath, "disconnected by host", true);
    }
}

void HostNetwork::pumpLocalPermissionRequests(uint64_t now) {
    std::vector<remoteflash::service::HostPermissionCommand> requests;
    {
        std::lock_guard lk(g_shared.permissionMutex);
        requests.swap(g_shared.permissionRequests);
    }
    bool any = false;
    for (const auto& request : requests) {
        if (!request.sessionId || !remoteflash::service::validPermissionGroup(request.group))
            continue;
        HostSession* s = sessionById(request.sessionId);
        if (!s || !s->activePath || s->activePath->drop || s->slot.reply().empty())
            continue;
        applyLocalPermission(*s, request.group, request.enabled);
        any = true;
    }
    if (any)
        publishIncomingSessions(now, /*force=*/true);
}

void HostNetwork::publishIncomingSessions(uint64_t now, bool force) {
    if (!force && now - lastIncomingPollUs < 200'000)
        return;
    lastIncomingPollUs = now;
    std::string snapshot;
    for (const auto& s : sessions) {
        const auto* p = s->activePath;
        if (!p || s->slot.reply().empty())
            continue;
        if (!snapshot.empty())
            snapshot += ' ';
        auto allow = effective(*s);
#ifdef RF_OS_WINDOWS
        if (canSwitchDisplay(*s))
            allow |= kCapVirtualDisplay;
#endif
        snapshot += std::to_string(s->id) + ',' + std::to_string(s->openedUs / 1'000'000 + wallClockOffsetSec) + ',' +
                    std::to_string(allow) + ',';
        if (s->grant) {
            constexpr char hex[] = "0123456789abcdef";
            const auto& actor = s->grant->actor;
            snapshot += "account:";
            for (size_t i = 0; i < actor.size(); ++i) {
                if (i == 4 || i == 6 || i == 8 || i == 10)
                    snapshot += '-';
                snapshot += hex[actor[i] >> 4];
                snapshot += hex[actor[i] & 15];
            }
        } else if (routeFor(*p) == 2) {
            snapshot += "relay";
        } else {
            snapshot += p->udp.toString();
        }
        snapshot += ',' + std::to_string(s->localPermissions) + ':' + std::to_string(s->localPermissionsRev);
    }
    if (snapshot != incomingSnapshot) {
        incomingSnapshot = std::move(snapshot);
        remoteflash::log::event("incoming", incomingSnapshot.c_str());
    }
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
        const auto stagedVerdict = s.clientAuthz.applyUpdate(p.stagedAllow->revision, p.stagedAllow->allow, reset);
        p.stagedAllow.reset();
        if (stagedVerdict == NegotiationVerdict::ProtocolError) {
            endSession(s, "invalid staged AllowUpdate");
            return false;
        }
    }
    s.hostAllow = host::applyLocalPermissions(s.grant ? kHostAllow & grantAllow(s.grant->permissions) : kHostAllow,
                                              s.localPermissions);
    s.hostAllowRev = 1;
    s.media.codecCaps = p.hello.codecCaps;
    s.inputPipe.reset();
    s.lastConsumedSeq = 0;
    s.lastPointerSeq = 0;
    s.pendingMove.reset();
    s.clipClock.reset();
    s.currentClipClock = 0;
    s.currentClipOrigin = 0;
    s.currentClipStatus = 0;
    s.currentClipPending = false;
    s.clipAuthToken = std::make_shared<std::atomic<bool>>(true);
    s.clipPngRx.reset();
    s.clipPngTx.reset();
    s.cursorSent = false;
    s.hostStatusDelivery = {};
    if (managed) {
        if (!configurePolicy(s))
            return false;
    } else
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
    pumpLocalDisconnects();
    pumpLocalPermissionRequests(now);
    std::erase_if(grantReplay, [now](const auto& entry) { return entry.second <= now; });
    std::erase_if(savedLocalPermissions, [now](const auto& entry) { return now - entry.second.savedUs > 30'000'000; });

    relay.pump(now);
    pumpFileAdmissions(now);
    pumpReconnectCredentials(now);
    if (managed)
        fileBudget.roll(relay::authNowSec());
    // Input injection and cursor polling are desktop-scoped: on the
    // lock/UAC desktop this thread has to be attached to it or every
    // SendInput silently lands nowhere. Throttled internally.
    followInputDesktop();
#ifdef RF_OS_WINDOWS
    pumpDisplay();
#endif
    pumpMonitor();
    if (!inputPaused())
        pollCursor();

    for (auto& p : paths) {
        if (p->drop)
            continue;
        if (p->isActive()) {
            if (const auto* s = sessionForPath(*p);
                s && s->grant && (now >= s->leaseDeadlineUs || !policyAllows(*s, now))) {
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
        if (auto* s = sessionForPath(*p); s && s->notifyPolicy)
            publishPolicy(*s);
        pumpReliable(*p, now);
    }

    if (managed && now - lastGrantStatusUs >= 5'000'000) {
        lastGrantStatusUs = now;
        for (const auto& s : sessions)
            if (s->grant)
                relay.grantStatus(*s->grant, true);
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

    if (statusPoller.due(now)) {
        const auto snapshot = systemStatus.snapshot();
        statusPoller.poll(now, snapshot.first, snapshot.second);
    }
    // Take a free slot before bulk producers refill the shared eight-message
    // window. A full window is retried next tick, not delayed another second.
    // Each session can occupy only one slot with status, leaving bulk traffic
    // the remaining slots. All sessions use the same cached sample.
    for (auto& s : sessions) {
        auto* p = s->activePath;
        if (!p)
            continue;
        const HostStatusGate gate{true,
                                  p->drop,
                                  p->isActive(),
                                  p->ch.encrypted,
                                  managed.has_value(),
                                  s->grant.has_value(),
                                  s->grant ? s->grant->permissions : uint8_t{0},
                                  s->leaseDeadlineUs};
        if (!gate.allowed(now))
            continue;
        queueHostStatus(s->hostStatusDelivery, p->ch.rtx, statusPoller.revision, statusPoller.sample);
    }

    pumpClipboard();
    pumpFileVerifications(now);
    pumpFileVerifyResults();
    if (uploadStateDirty && !uploadStatePath.empty() && now >= nextUploadSaveUs) {
        uploadStateDirty = false;
        nextUploadSaveUs = now + 1'000'000;
        if (!saveIncomingFiles(files, uploadStatePath))
            remoteflash::log::warn("file transfer: cannot persist upload state\n");
    }

    // The file browser advances its listings and downloads here: the work
    // per tick is bounded, so the network loop keeps its latency.
    visitSessionsSafely(
        sessions,
        [&](HostSession& value) {
            auto* s = &value;
            if (!s->activePath || s->activePath->drop)
                return;
            if (!s->uploads.empty() && fileBudget.ready(s->route, true, now) && s->activePath->ch.rtx.inFlight() < 8) {
                auto item = std::move(s->uploads.front());
                s->uploads.pop_front();
                sendTo(*s->activePath, item.ack, true);
                handleFileMessage(*s, item.message, false);
            }
        },
        [&](HostSession& s) {
            if (!s.activePath || s.activePath->drop)
                return;
            SessionFileTransport tx(s, policy, fileBudget, *this);
            browser.pump(s.id, tx);
        });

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
            bool budgetWaiting = false;
            for (const auto& s : sessions)
                if (!it->second.retiredAtUs && uploadOwner(s->nonce, s->id) == it->second.owner &&
                    !fileBudget.ready(s->route, true, now))
                    budgetWaiting = true;
            if (budgetWaiting && !it->second.retiredAtUs)
                it->second.lastTouchedUs = now;
            const bool clipStaging = (it->second.flags & kFileMetaFlagClipboard) != 0;
            const bool incomplete = it->second.received != it->second.chunkCount;
            // Incomplete nonce-keyed uploads keep their persisted metadata
            // (and partial file) until resumed or explicitly cancelled, so a
            // longer host outage does not discard resumable state. Completed
            // upload records and clipboard staging metadata still expire.
            if (!budgetWaiting && !clipStaging && !incomplete && now - it->second.lastTouchedUs > ttl) {
                closeUploadBatch(it->first, 3);
                remoteflash::log::debug("file transfer: %s completion record expired\n",
                                        it->second.displayName.c_str());
                it->second.out.close();
                it = files.erase(it);
                uploadStateDirty = true;
            } else if (!budgetWaiting && clipStaging && now - it->second.lastTouchedUs > ttl) {
                closeUploadBatch(it->first, 3);
                it->second.out.close();
                if (auto pull = clipPulls.find(it->first); pull != clipPulls.end()) {
                    if (pull->second.bridge)
                        pull->second.bridge->fail(pull->second.index);
                    clipPulls.erase(pull);
                }
                it = files.erase(it);
            } else {
                ++it;
            }
        }
    }

    std::erase_if(paths, [now](const auto& p) {
        if (!p->drop)
            return false;
        if (p->tcp && !p->tcp->closed()) {
            if (now < p->tcpCloseDeadlineUs)
                return false;
            p->tcp->close();
        }
        return true;
    });
    publishIncomingSessions(now);
}

void HostNetwork::run() {
    if (managed) {
        const auto issuer = grantHash(managed->issuerKey);
        std::string name = "resources-";
        constexpr char hex[] = "0123456789abcdef";
        for (size_t i = 0; i < 16; ++i) {
            name += hex[issuer[i] >> 4];
            name += hex[issuer[i] & 15];
        }
        name += '-';
        name.append(managed->device.begin(), managed->device.end());
        if (!relay::validId(name.c_str() + name.size() - relay::kIdSize) ||
            !fileBudget.load(remoteflash::state::file(name.c_str())) ||
            !ended.load(fileBudget.checkpoint + ".ended", relay::authNowSec())) {
            remoteflash::log::error("cannot load resource policy state\n");
            g_shared.run = false;
            return;
        }
        fileBudget.roll(relay::authNowSec());
    }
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
            if (s->grant)
                finishGrant(*s->grant);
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
