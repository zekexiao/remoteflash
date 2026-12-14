// Reliable application messages on top of the control channel: session
// negotiation, authorization updates, session config, clipboard versions and
// file uploads. These run only once a message is complete and ordered.

#include <algorithm>
#include <cstring>

#include "clipboard_sync.h"
#include "file_receiver.h"
#include "host_network_impl.h"
#include "remoteflash/log.h"
#include "remoteflash/relay_auth.h"
#include "remoteflash/session_state.h"
#include "shared_state.h"

#ifdef _WIN32
bool HostNetwork::canSwitchDisplay(const HostSession& s) const {
    constexpr auto required = kCapKeyPhysical | kCapPointer;
    return s.activePath && s.activePath->isActive() && !s.activePath->drop && s.activePath->ch.encrypted &&
           (!managed || (s.grant && (s.grant->permissions & kGrantView))) && (effective(s) & required) == required;
}

void HostNetwork::requestDisplay(HostSession& s, VirtualDisplayRequestMsg request) {
    if (s.displayReplies.size() >= 16) {
        terminatePath(*s.activePath, "virtual display request overflow");
        return;
    }
    {
        std::lock_guard lk(state.m);
        auto& d = state.display;
        const auto reply = [&](VirtualDisplayStatus status) {
            s.displayReplies.push_back({request.requestId, status, d.owner == s.id && d.active});
        };
        if (!canSwitchDisplay(s))
            return reply(VirtualDisplayStatus::Denied);
        if (sessions.size() != 1 || d.revoked || d.request || d.recovering || (d.owner && d.owner != s.id))
            return reply(VirtualDisplayStatus::Busy);
        if ((!d.active && request.action == VirtualDisplayAction::Restore) ||
            (d.switched && request.action == VirtualDisplayAction::Add))
            return reply(VirtualDisplayStatus::Ok);
        d.owner = s.id;
        d.request = request;
        ++state.displayGeneration;
    }
    displayPaused = true;
    onInputAuthorizationChanged(s);
}

void HostNetwork::revokeDisplay(uint64_t sid) {
    std::lock_guard lk(state.m);
    auto& d = state.display;
    if (d.owner == sid && !d.revoked) {
        d.revoked = true;
        displayPaused = true;
        ++state.displayGeneration;
    }
}

void HostNetwork::pumpDisplay() {
    {
        std::lock_guard lk(state.m);
        auto& d = state.display;
        if (state.updatedBounds) {
            monRect = *state.updatedBounds;
            state.updatedBounds.reset();
        }
        if (d.owner) {
            auto* s = sessionById(d.owner);
            if (!d.revoked && (!s || !canSwitchDisplay(*s))) {
                d.revoked = true;
                displayPaused = true;
                ++state.displayGeneration;
            }
            if (d.result) {
                if (s && d.result->requestId) {
                    if (d.revoked)
                        d.result->status = VirtualDisplayStatus::Denied;
                    s->displayReplies.push_back(*d.result);
                }
                d.result.reset();
                d.request.reset();
                displayPaused = !d.ready || (d.revoked && d.switched);
                if (!displayPaused) {
                    monRect = d.bounds;
                    if (s)
                        s->cursorSent = false;
                }
                if (d.recovering && !d.revoked)
                    d.retryUs = nowUs() + 5'000'000;
                if (!d.active && !d.recovering && d.ready)
                    d = {};
            }
            // A failed restore retains exclusive ownership. Retry even if the
            // session has gone away. Zero is reserved for internal requests.
            if (d.owner && !d.request && (d.revoked || d.recovering) && nowUs() >= d.retryUs) {
                d.request = VirtualDisplayRequestMsg{0, VirtualDisplayAction::Restore};
                d.retryUs = nowUs() + 5'000'000;
                displayPaused = true;
                ++state.displayGeneration;
            }
        }
    }
    for (auto& s : sessions) {
        if (!s->activePath || s->displayReplies.empty())
            continue;
        uint8_t bytes[16];
        const auto n = writeVirtualDisplayResult(bytes, s->displayReplies.front());
        if (n && s->activePath->ch.rtx.queue({bytes, n}))
            s->displayReplies.pop_front();
    }
}
#endif

void HostNetwork::handleSessionOpen(HostPath& p, std::vector<uint8_t>& msg) {
    SessionOpenMsg request;
    std::optional<SessionGrant> grant;
    uint64_t deadline = 0;
    if (managed) {
        SessionGrantBytes bytes{};
        GrantProof proof{};
        grant.emplace();
        KeyReply reply;
        reply.ciphertext = p.ciphertext;
        std::copy_n(identity.pk, kIdentityPublicKeySize, reply.identityKey.begin());
        reply.version = kManagedProtocolVersion;
        const auto now = relay::authNowSec();
        if (!parseManagedOpen(msg, request, bytes, proof) || !validateSessionGrant(bytes, *managed, now, *grant) ||
            ended.blocked(grant->jti, now) ||
            !verifyGrantProof(proof, bytes, request, grantHandshakeHash(p.clientPublic, reply),
                              grant->controller.data())) {
            terminatePath(p, "invalid managed session grant");
            return;
        }
        deadline = nowUs() + (grant->expires - now) * 1'000'000;
    } else if (!parseSessionOpen(msg, request)) {
        dropPath(p, "malformed SessionOpen");
        return;
    }
    if (!allowWithinCaps(request.caps, request.allow)) {
        dropPath(p, "SessionOpen allow outside caps");
        return;
    }
    if (std::find(locallyDisconnected.begin(), locallyDisconnected.end(), request.nonce) != locallyDisconnected.end()) {
        terminatePath(p, "disconnected by host", true);
        return;
    }
    if (HostSession* existing = sessionForPath(p)) {
        if (grant && existing->grant) {
            const auto& current = *existing->grant;
            if (existing->nonce != request.nonce || current.jti != grant->jti || current.actor != grant->actor ||
                current.controller != grant->controller || current.permissions != grant->permissions ||
                nowUs() >= existing->leaseDeadlineUs) {
                terminatePath(p, "managed session renewal rejected");
                return;
            }
            if (grant->expires > current.expires) {
                existing->grant = grant;
                existing->leaseDeadlineUs = deadline;
                grantReplay[grant->jti] = deadline;
            }
            if (existing->hostAllowRev > 1) {
                existing->notifyPolicy = true;
                return;
            }
            if (!existing->slot.reply().empty())
                p.ch.rtx.queue(existing->slot.reply());
            return;
        }
        const auto verdict = existing->slot.tryActivate(p.id, msg);
        if (verdict == ActivationVerdict::Error) {
            dropPath(p, "conflicting SessionOpen on the claiming candidate");
            return;
        }
        if (verdict == ActivationVerdict::Replay && !existing->slot.reply().empty())
            p.ch.rtx.queue(existing->slot.reply());
        return;
    }
    if (p.sessionUsedTemp && p.tempKeyGen != tempKeyGen) {
        const auto it = tempGenOwnerNonce.find(p.tempKeyGen);
        if (it == tempGenOwnerNonce.end() || it->second != request.nonce || request.nonce == 0) {
            dropPath(p, "temporary password already rotated");
            return;
        }
    }
#ifdef _WIN32
    // Reject explicitly, since the reliable SessionOpen is already ACKed.
    {
        std::unique_lock lk(state.m);
        if (state.display.owner) {
            lk.unlock();
            terminatePath(p, "virtual display reserved by another session");
            return;
        }
    }
#endif
    uint64_t switchOpened = 0, switchActivity = 0, switchBytes = 0;
    if (auto* prior = sessionForNonce(request.nonce)) {
        // A managed switch needs a fresh proof bound to the candidate's KEM
        // transcript. A bare nonce or a replay of the old proof is insufficient.
        if (!grant || !prior->grant || prior->grant->jti != grant->jti || prior->grant->actor != grant->actor ||
            prior->grant->controller != grant->controller || prior->grant->permissions != grant->permissions ||
            prior->grant->expires > grant->expires || nowUs() >= prior->leaseDeadlineUs)
            return;
        HostSession candidate;
        candidate.id = prior->id;
        candidate.activePath = &p;
        candidate.route = routeFor(p);
        candidate.openedUs = prior->openedUs;
        candidate.activityUs = prior->activityUs;
        if (!policyAllows(candidate, nowUs())) {
            terminatePath(p, "managed switch denied by policy");
            return;
        }
        switchBytes = prior->batchBytes;
        auto* old = prior->activePath;
        const auto opened = prior->openedUs, activity = prior->activityUs;
        endSession(*prior, "authenticated path switch", false, true);
        if (old)
            dropPath(*old, "superseded managed path");
        grantReplay.erase(grant->jti);
        switchOpened = opened;
        switchActivity = activity;
    }
    if (sessions.size() >= kMaxSessions) {
        remoteflash::log::warn("host session limit (%zu) reached, ignoring SessionOpen on path %llu\n", kMaxSessions,
                               static_cast<unsigned long long>(p.id));
        return;
    }
    if (grant && (grantReplay.size() >= 4096 || !grantReplay.emplace(grant->jti, deadline).second)) {
        terminatePath(p, "managed session replay rejected");
        return;
    }

    auto created = std::make_unique<HostSession>();
    if (switchOpened) {
        created->batchBytes = switchBytes;
        created->openedUs = switchOpened;
        created->activityUs = switchActivity;
    }
    created->grant = grant;
    created->leaseDeadlineUs = deadline;
    created->id = nextSessionId++;
    HostSession* s = created.get();
    if (s->slot.tryActivate(p.id, msg) != ActivationVerdict::Claimed)
        return;
    sessions.push_back(std::move(created));

    if (!activatePath(*s, p, request))
        return;
    s->nonce = request.nonce;
    if (s->grant)
        relay.grantStatus(*s->grant, true);
    // Rotation happens once, when the host first accepts this candidate's
    // SessionOpen - not on the handshake proof.
    if (p.sessionUsedTemp) {
        const bool usedCurrentTemp = (p.tempKeyGen == tempKeyGen);
        p.sessionUsedTemp = false;
        p.altKeys.clear();
        if (usedCurrentTemp) {
            if (const std::string rotated = passwords.rotateTempAfterUse(); !rotated.empty()) {
                tempGenOwnerNonce[p.tempKeyGen] = request.nonce;
                if (tempGenOwnerNonce.size() > 64)
                    tempGenOwnerNonce.erase(tempGenOwnerNonce.begin());
                ++tempKeyGen;
                for (auto& other : paths) {
                    if (other.get() == &p || other->drop)
                        continue;
                    other->altKeys.erase(std::remove_if(other->altKeys.begin(), other->altKeys.end(),
                                                        [](const HostPath::AltKey& ak) { return ak.isTemp; }),
                                         other->altKeys.end());
                }
                remoteflash::log::consoleOnly("access password: %s", rotated.c_str());
                remoteflash::log::event("password", rotated.c_str());
            }
        }
    }
    uint8_t reply[24];
    const size_t n = buildSessionOpen(reply, kHostCaps, s->hostAllow, request.nonce);
    if (!n) {
        dropPath(p, "cannot build SessionOpen reply");
        return;
    }
    s->slot.setReply({reply, n});
    p.ch.rtx.queue({reply, n});
    // Capabilities follow the SessionOpen reply in the same ordered stream, so
    // the client has them before it picks its first media requirement.
    uint8_t info[1 + kMediaInfoBodySize];
    if (const size_t infoLen = buildMediaInfo(info, policy.media(mediaInfo, s->route)); infoLen)
        p.ch.rtx.queue({info, infoLen});
    queueHostInfo(*s, p);
    flushPendingApps(*s);
}

void HostNetwork::queueHostInfo(HostSession& s, HostPath& p) {
    HostInfoMsg hostInfo;
    uint64_t rev = 0;
    {
        std::lock_guard lk(state.m);
        hostInfo = state.hostInfo;
        rev = state.hostInfoRev;
    }
    if (p.udp.ip != 0) {
        if (auto localIp = Endpoint::localIpFor(p.udp); !localIp.empty())
            hostInfo.hostIp = std::move(localIp);
    }
    uint8_t buf[300];
    if (const size_t len = buildHostInfo(buf, hostInfo); len) {
        p.ch.rtx.queue({buf, len});
        s.sentHostInfoRev = rev;
    }
}

void HostNetwork::handleAllowUpdate(HostPath& p, std::vector<uint8_t>& msg) {
    AllowUpdateMsg upd;
    if (!parseAllowUpdate(msg, upd))
        return;
    HostSession* s = sessionForPath(p);
    if (!s) {
        if (!p.stagedAllow || upd.revision > p.stagedAllow->revision)
            p.stagedAllow = upd;
        return;
    }
    bool reset = false;
    const auto verdict = s->clientAuthz.applyUpdate(upd.revision, upd.allow, reset);
    if (verdict == NegotiationVerdict::ProtocolError) {
        terminatePath(p, "invalid AllowUpdate");
        return;
    }
    if (reset) {
#ifdef _WIN32
        if (!canSwitchDisplay(*s))
            revokeDisplay(s->id);
#endif
        onInputAuthorizationChanged(*s);
        s->clipPngRx.reset();
        s->clipPngTx.reset();
        p.ch.rtx.discardPayloadTag(static_cast<uint8_t>(ReliableApp::ClipUpdate));
        {
            std::lock_guard lk(clip.m);
            const uint64_t sid = s->id;
            clip.incoming.erase(std::remove_if(clip.incoming.begin(), clip.incoming.end(),
                                               [sid](const IncomingClip& c) { return c.sessionId == sid; }),
                                clip.incoming.end());
        }
        if (!(effective(*s) & kCapFileUpload))
            closeIncomingFiles(files, uploadOwner(s->nonce, s->id));
        // Losing the browse permission closes the download handles and drops
        // the running listing of this session.
        if (!(effective(*s) & kCapFileBrowse))
            browser.closeSession(s->id);
        flushPendingApps(*s);
    }
}

void HostNetwork::dispatchApp(HostPath& p, std::vector<uint8_t>& msg) {
    if (msg.empty())
        return;
    const auto tag = static_cast<ReliableApp>(msg[0]);
    if (tag == ReliableApp::SessionOpen || (managed && tag == ReliableApp::ManagedOpen)) {
        handleSessionOpen(p, msg);
        return;
    }
    if (tag == ReliableApp::AllowUpdate) {
        handleAllowUpdate(p, msg);
        return;
    }
    HostSession* s = sessionForPath(p);
    if (!s)
        return;  // candidates may handshake, but never execute business
    switch (tag) {
#ifdef _WIN32
    case ReliableApp::VirtualDisplayRequest: {
        VirtualDisplayRequestMsg request;
        if (readVirtualDisplayRequest(msg, request) && s->activePath == &p)
            requestDisplay(*s, request);
        return;
    }
#endif
    case ReliableApp::SessionConfig: {
        SessionConfigMsg cfg;
        if (!parseSessionConfig(msg, cfg))
            return;
        if (cfg.revision <= s->lastConfigRev)
            return;
        s->lastConfigRev = cfg.revision;
        // Full overwrite: every field replaces the previous requirement, so a
        // value that becomes 0 really removes the cap instead of freezing it.
        const uint32_t bitrate = cfg.bitrateCapMbps <= 1000 ? cfg.bitrateCapMbps : 0;
        const int fps = cfg.fpsCap <= 240 ? cfg.fpsCap : 0;
        const uint8_t codec = cfg.codec <= static_cast<uint8_t>(Codec::Hevc) ? cfg.codec : kMediaCodecAuto;
        const uint8_t chroma = cfg.chroma <= kMediaChromaGray ? cfg.chroma : kMediaChromaAuto;
        s->media.capBitrateMbps = bitrate;
        s->media.capFps = fps;
        s->media.codecPref = codec;
        s->media.chromaPref = chroma;
        syncVideoTarget(*s);
        const char* codecName = codec == kMediaCodecAuto ? "auto" : codec == 0 ? "h264" : "hevc";
        const char* chromaName = chroma == kMediaChromaAuto     ? "auto"
                                 : chroma == kMediaChromaYuv444 ? "444"
                                 : chroma == kMediaChromaGray   ? "gray"
                                                                : "420";
        remoteflash::log::info("session %llu config: %u Mbps cap, %d fps cap, codec %s, chroma %s\n",
                               static_cast<unsigned long long>(s->id), bitrate, fps, codecName, chromaName);
        return;
    }
    case ReliableApp::ClipResult: {
        ClipResultMsg res;
        if (!parseClipResult(msg, res))
            return;
        if (res.status != static_cast<uint8_t>(ClipStatus::Applied))
            remoteflash::log::warn("clipboard: client %llu could not apply clock %llu (status %u)\n",
                                   static_cast<unsigned long long>(s->id), static_cast<unsigned long long>(res.clock),
                                   res.status);
        return;
    }
    case ReliableApp::InputOp: {
        InputOpMsg op;
        if (!parseInputOp(msg, op))
            return;
        std::vector<std::vector<uint8_t>> executed;
        if (!s->inputPipe.push(
                op.seq, msg, nowUs(),
                [this, s](uint64_t seq, const std::vector<uint8_t>& m) { return gate(*s, seq, m); }, executed)) {
            terminatePath(p, "input sequencing failure");
            return;
        }
        for (const auto& m : executed)
            executeOp(*s, m);
        s->lastConsumedSeq = std::max(s->lastConsumedSeq, s->inputPipe.nextSeq() - 1);
        applyPendingMove(*s);
        return;
    }
    case ReliableApp::ClipUpdate: handleClipUpdate(*s, msg); return;
    case ReliableApp::FileMeta: handleFileMessage(*s, msg, true); return;
    case ReliableApp::FileChunk: handleFileMessage(*s, msg, false); return;
    case ReliableApp::DirList: handleDirListMessage(*s, msg); return;
    case ReliableApp::FileGet: handleFileGetMessage(*s, msg); return;
    case ReliableApp::FileAck: handleFileAckMessage(*s, msg); return;
    case ReliableApp::FileCtl: handleFileCtlMessage(*s, msg); return;
    case ReliableApp::FileOp: handleFileOpMessage(*s, msg); return;
    default: return;  // tx-only tags never arrive inbound
    }
}

void HostNetwork::flushPendingApps(HostSession& s) {
    if (s.pendingApps.empty() || !s.activePath)
        return;
    const uint64_t sid = s.id;
    auto pending = std::move(s.pendingApps);
    s.pendingApps.clear();
    for (auto& item : pending) {
        HostSession* live = sessionById(sid);
        if (!live || !live->activePath)
            return;
        dispatchApp(*live->activePath, item.msg);
    }
}

bool HostNetwork::stashFuture(HostSession& s, const std::vector<uint8_t>& msg, uint64_t now) {
    size_t bytes = msg.size();
    for (const auto& item : s.pendingApps)
        bytes += item.msg.size();
    if (s.pendingApps.size() >= kPendingAppMax || bytes > kPendingAppBytesMax ||
        (!s.pendingApps.empty() && now - s.pendingApps.front().receivedUs > kPendingAppAgeUs)) {
        if (s.activePath)
            terminatePath(*s.activePath, "authorization staging overflow");
        return false;
    }
    s.pendingApps.push_back({now, msg});
    return true;
}

void HostNetwork::handleFileMessage(HostSession& s, std::vector<uint8_t>& msg, bool meta) {
    FileOpResult r;
    AllowAuth auth{};
    if (msg.size() >= 1 + kAllowAuthSize) {
        ByteReader ar({msg.data() + 1, msg.size() - 1});
        read(ar, auth);
        r.status = FileStatus::Rejected;
        if (msg.size() >= 1 + kAllowAuthSize + 4)
            std::memcpy(&r.fileId, msg.data() + 1 + kAllowAuthSize, 4);
        if (meta) {
            r.part = kFileResultMetaPart;
        } else if (msg.size() >= 1 + kAllowAuthSize + 8) {
            std::memcpy(&r.part, msg.data() + 1 + kAllowAuthSize + 4, 4);
        }
    }
    if (auth.senderAllowRev > s.clientAuthz.revision()) {
        stashFuture(s, msg, nowUs());
        return;
    }
    if (auth.senderAllowRev < s.clientAuthz.revision() || auth.receiverAllowRev < s.hostAllowRev) {
        r.status = FileStatus::Rejected;
    } else if (!(effective(s) & kCapFileUpload)) {
        r.status = FileStatus::Rejected;
    } else {
        const auto owner = uploadOwner(s.nonce, s.id);
        const auto it = files.find(FileKey{owner, r.fileId});
        FileMetaMsg header;
        FileChunkMsg chunk;
        const bool known = it != files.end();
        const auto maximum = policy.limits[ResourcePolicy::FileBytes];
        if (meta) {
            if (!managed || (parseFileMeta(msg, header) && header.fileSize <= maximum &&
                             fileBudget.permits(policy, s.batchBytes, known ? 0 : header.fileSize)))
                r = handleFileMeta(files, owner, msg);
        } else if (!managed) {
            r = handleFileChunk(files, owner, msg);
        } else if (known && it->second.fileSize <= maximum && parseFileChunk(msg, chunk) &&
                   chunk.chunkIndex < it->second.chunkCount) {
            const bool duplicate = it->second.bitmap[chunk.chunkIndex / 64] & (1ull << (chunk.chunkIndex % 64));
            if (duplicate || (fileBudget.ready(s.route, true, nowUs()) &&
                              fileBudget.permits(policy, s.batchBytes, chunk.data.size()))) {
                if (!duplicate) {
                    s.activityUs = nowUs();
                    if (!fileBudget.charge(policy, s.route, true, chunk.data.size(), s.activityUs, policy.serial)) {
                        // Housekeeping closes sessions outside the upload queue iteration.
                        remoteflash::log::error("cannot persist file quota\n");
                        return;
                    }
                    s.batchBytes += chunk.data.size();
                }
                r = handleFileChunk(files, owner, msg);
            }
        }
    }
    if (!s.activePath)
        return;
    uint8_t out[32];
    const size_t n = buildFileResult(out, r.fileId, r.part, r.status);
    if (n)
        s.activePath->ch.rtx.queue({out, n});
    if (meta && r.status == FileStatus::Accepted)
        queueFileResume(s, r.fileId);
}

// Tells the client which chunks are already on disk. Older clients ignore it
// and resend everything; duplicate chunks are accepted.
void HostNetwork::queueFileResume(HostSession& s, uint32_t fileId) {
    if (!s.activePath)
        return;
    const auto it = files.find(FileKey{uploadOwner(s.nonce, s.id), fileId});
    if (it == files.end())
        return;
    const IncomingFile& f = it->second;
    const std::vector<uint8_t> bitmap = f.received ? incomingFileBitmap(f) : std::vector<uint8_t>();
    size_t off = 0;
    do {
        const size_t len = std::min(kFileResumeSliceBytes, bitmap.size() - off);
        std::vector<uint8_t> msg(1 + kFileResumeHeaderSize + len);
        const size_t n = buildFileResume(msg, fileId, static_cast<uint32_t>(off), off + len == bitmap.size(),
                                         {bitmap.data() + off, len});
        if (!n || !s.activePath->ch.rtx.queue({msg.data(), n}))
            remoteflash::log::warn("file transfer: cannot queue resume bitmap for %s\n", f.displayName.c_str());
        off += len;
    } while (off < bitmap.size());
}

// The file browser answers a request it may not execute with an explicit
// denial instead of staying silent, so the client can show the reason. The
// authorization revision is checked like for an upload: a request written
// against a newer revision waits for that revision, a stale one is refused.
void HostNetwork::handleDirListMessage(HostSession& s, std::vector<uint8_t>& msg) {
    DirListMsg req;
    if (!parseDirList(msg, req))
        return;
    if (req.auth.senderAllowRev > s.clientAuthz.revision()) {
        stashFuture(s, msg, nowUs());
        return;
    }
    if (!s.activePath)
        return;
    SessionFileTransport tx(s, policy, fileBudget);
    if (req.auth.senderAllowRev < s.clientAuthz.revision() || req.auth.receiverAllowRev < s.hostAllowRev ||
        !(effective(s) & kCapFileBrowse) || !policy.has(ResourcePolicy::Browse)) {
        browser.denyDirList(s.id, req.requestId, tx);
        return;
    }
    browser.onDirList(req, s.id, tx);
}

void HostNetwork::handleFileGetMessage(HostSession& s, std::vector<uint8_t>& msg) {
    FileGetMsg req;
    if (!parseFileGet(msg, req))
        return;
    if (req.auth.senderAllowRev > s.clientAuthz.revision()) {
        stashFuture(s, msg, nowUs());
        return;
    }
    if (!s.activePath)
        return;
    SessionFileTransport tx(s, policy, fileBudget);
    if (req.auth.senderAllowRev < s.clientAuthz.revision() || req.auth.receiverAllowRev < s.hostAllowRev ||
        !(effective(s) & kCapFileBrowse) || !policy.has(ResourcePolicy::Download) ||
        !policy.limits[ResourcePolicy::DownloadKbps] || !policy.paths[s.route].file) {
        browser.denyFileGet(s.id, req.transferId, tx);
        return;
    }
    browser.onFileGet(req, s.id, tx);
}

// The acknowledgement of a downloaded chunk carries no authorization: it
// only advances the transfer of the session that sent it.
void HostNetwork::handleFileAckMessage(HostSession& s, std::vector<uint8_t>& msg) {
    FileAckMsg ack;
    if (!parseFileAck(msg, ack))
        return;
    browser.onFileAck(ack, s.id);
}

// A control message addresses either a download of this session or one of
// its uploads; the transfer id decides which side owns it.
void HostNetwork::handleFileCtlMessage(HostSession& s, std::vector<uint8_t>& msg) {
    FileCtlMsg ctl;
    if (!parseFileCtl(msg, ctl))
        return;
    if (ctl.auth.senderAllowRev > s.clientAuthz.revision()) {
        stashFuture(s, msg, nowUs());
        return;
    }
    if (ctl.auth.senderAllowRev < s.clientAuthz.revision() || ctl.auth.receiverAllowRev < s.hostAllowRev)
        return;  // stale: the client works against an older authorization
    if (browser.hasDownload(s.id, ctl.transferId)) {
        if (!(effective(s) & kCapFileBrowse))
            return;
        browser.onFileCtl(ctl, s.id);
        return;
    }
    if (ctl.action != static_cast<uint8_t>(FileCtlAction::Cancel))
        return;  // uploads only support a cancel
    if (!(effective(s) & kCapFileUpload))
        return;
    cancelIncomingFile(files, uploadOwner(s.nonce, s.id), ctl.transferId);
}

void HostNetwork::handleFileOpMessage(HostSession& s, std::vector<uint8_t>& msg) {
    FileOpMsg req;
    if (!parseFileOp(msg, req))
        return;
    if (req.auth.senderAllowRev > s.clientAuthz.revision()) {
        stashFuture(s, msg, nowUs());
        return;
    }
    if (!s.activePath)
        return;
    SessionFileTransport tx(s, policy, fileBudget);
    if (req.auth.senderAllowRev < s.clientAuthz.revision() || req.auth.receiverAllowRev < s.hostAllowRev ||
        !(effective(s) & kCapFileModify) || !policy.has(ResourcePolicy::RemoveFile + req.op - 1)) {
        browser.denyFileOp(s.id, req.requestId, tx);
        return;
    }
    browser.onFileOp(req, s.id, tx);
}

void HostNetwork::handleClipUpdate(HostSession& s, std::vector<uint8_t>& msg) {
    ClipUpdateMsg update;
    if (!parseClipUpdate(msg, update))
        return;
    if (update.auth.senderAllowRev > s.clientAuthz.revision()) {
        stashFuture(s, msg, nowUs());
        return;
    }
    ClipStatus status = ClipStatus::Applied;
    bool apply = true;
    const bool png = update.mode == static_cast<uint8_t>(ClipMode::Png);
    if (update.auth.senderAllowRev < s.clientAuthz.revision() || update.auth.receiverAllowRev != s.hostAllowRev) {
        status = ClipStatus::Stale;
        apply = false;
    } else if (!(effective(s) & kCapClipToHost) || (png && !(s.clientAuthz.snapshot().caps & kCapClipPng))) {
        status = ClipStatus::Denied;
        apply = false;
    }
    if (apply && s.currentClipClock != 0) {
        if (update.clock == s.currentClipClock && s.currentClipOrigin == ClipOrigin::Client) {
            status = static_cast<ClipStatus>(s.currentClipStatus);  // repeat the earlier result
            apply = false;
        } else if (!ClipClock::newer(update.clock, ClipOrigin::Client, s.currentClipClock, s.currentClipOrigin)) {
            status = ClipStatus::Stale;  // the local clipboard is already newer
            apply = false;
        }
    }
    if (apply) {
        std::string data;
        if (png) {
            auto complete = s.clipPngRx.accept(update);
            if (!complete)
                return;
            data = std::move(*complete);
        } else {
            s.clipPngRx.reset();
            data.assign(reinterpret_cast<const char*>(update.data.data()), update.data.size());
        }
        s.clipClock.observeRemote(update.clock);
        s.currentClipClock = update.clock;
        s.currentClipOrigin = ClipOrigin::Client;
        s.currentClipStatus = static_cast<uint8_t>(ClipStatus::Applied);
        std::lock_guard lk(clip.m);
        clip.incoming.push_back({s.id, update.clock, update.mode, std::move(data)});
        while (clip.incoming.size() > 8)
            clip.incoming.pop_front();
        remoteflash::log::info("clipboard: received from session %llu clock %llu mode %u (%zu bytes)\n",
                               static_cast<unsigned long long>(s.id), static_cast<unsigned long long>(update.clock),
                               update.mode, update.data.size());
        return;  // ClipResult follows after the OS write
    }
    queueClipResult(s, update.clock, status);
}

void HostNetwork::queueClipResult(HostSession& s, uint64_t clock, ClipStatus status) {
    if (!s.activePath)
        return;
    uint8_t m[32];
    const size_t n = buildClipResult(m, clock, status);
    if (n)
        s.activePath->ch.rtx.queue({m, n});
}

void HostNetwork::publishClipToSession(HostSession& s, uint8_t mode, const std::string& data) {
    if (!s.activePath || !(effective(s) & kCapClipFromHost))
        return;
    const bool png = mode == static_cast<uint8_t>(ClipMode::Png);
    if (png &&
        (!(s.clientAuthz.snapshot().caps & kCapClipPng) || data.size() > kClipPngMaxBytes || !isClipboardPng(data)))
        return;
    const uint64_t clock = s.clipClock.publish();
    s.currentClipClock = clock;
    s.currentClipOrigin = ClipOrigin::Host;
    s.currentClipStatus = static_cast<uint8_t>(ClipStatus::Applied);
    const AllowAuth auth{s.hostAllowRev, s.clientAuthz.revision()};
    s.clipPngTx.reset();
    if (png) {
        s.clipPngTx.begin(clock, auth, data);
        return;
    }
    std::vector<uint8_t> m(1 + kAllowAuthSize + 8 + 1 + data.size());
    const size_t n = buildClipUpdate(m, auth, clock, static_cast<ClipMode>(mode),
                                     {reinterpret_cast<const uint8_t*>(data.data()), data.size()});
    if (n)
        s.activePath->ch.rtx.queue(std::span<const uint8_t>(m.data(), n));
}

void HostNetwork::pumpClipboard() {
    if (sessions.empty())
        return;
    for (;;) {
        LocalClip item;
        {
            std::lock_guard lk(clip.m);
            if (clip.outgoing.empty())
                break;
            item = std::move(clip.outgoing.front());
            clip.outgoing.pop_front();
        }
        for (auto& s : sessions)
            publishClipToSession(*s, item.mode, item.data);
    }
    for (;;) {
        ClipApplyResult result;
        {
            std::lock_guard lk(clip.m);
            if (clip.results.empty())
                break;
            result = std::move(clip.results.front());
            clip.results.pop_front();
        }
        if (HostSession* origin = sessionById(result.sessionId))
            queueClipResult(*origin, result.clock, static_cast<ClipStatus>(result.status));
        if (result.status == static_cast<uint8_t>(ClipStatus::Applied)) {
            for (auto& other : sessions) {
                if (other->id != result.sessionId)
                    publishClipToSession(*other, result.mode, result.data);
            }
        }
    }
    for (auto& s : sessions) {
        if (s->activePath && (effective(*s) & kCapClipFromHost))
            s->clipPngTx.pump(s->activePath->ch.rtx, {s->hostAllowRev, s->clientAuthz.revision()});
    }
}
