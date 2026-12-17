// Reliable application messages and the active session's business pump:
// authorization/config exchange, clipboard versions, file uploads, media
// NACK/feedback and the full-load path probe.

#include <algorithm>
#include <filesystem>
#include <limits>

#include "net_session.h"
#include "remoteflash/clock.h"
#include "remoteflash/host_status_state.h"
#include "remoteflash/crypto.h"
#include "remoteflash/log.h"
#include "remoteflash/utf8_path.h"

namespace remoteflash {

namespace {
// Give the host time to answer an accepted FileMeta with FileResume before
// falling back to resending everything. FileResume is a reliable message that
// can still be lost or delayed; the fallback keeps an upload from stalling
// indefinitely when it does not arrive, and duplicate chunks are accepted by
// the host. A late FileResume after the fallback is ignored.
constexpr uint64_t kFileResumeWaitUs = 300'000;
// No host write confirmation for this long means the upload is stuck; abort it
// instead of occupying a transfer slot forever.
constexpr uint64_t kFileProgressTimeoutUs = 30'000'000;
// Reliable messages the file traffic may keep in flight. Input and clipboard
// share the same window, so the files stay well below its limit.
constexpr size_t kFileInFlightBudget = 6;
// Chunks of a single upload in flight at a time: one upload must not eat
// the whole window while other transfers wait.
constexpr size_t kUploadInFlight = 2;
// Bounded native network diagnostics: emit state transitions immediately with
// at most one summary per second, and while an abnormal burst continues emit a
// bounded summary every five seconds. Healthy steady state stays quiet.
constexpr uint64_t kNetDiagMinGapUs = 1'000'000;
constexpr uint64_t kNetDiagPeriodicUs = 5'000'000;
}  // namespace

void StreamClient::NetSession::resetNetworkDiagnostics(uint64_t now) {
    diagLastSummaryUs = now;
    diagLastNacks = client.stats.nacksSent.load(std::memory_order_relaxed);
    diagLastBacklogDrops = client.stats.backlogDrops.load(std::memory_order_relaxed);
    diagLastKeyRequests = diagKeyRequests;
    diagLastQualityBand = -1;
    diagLastLossBand = 0;
    diagLastBacklogBand = 0;
    diagLastLatencyBand = 0;
    diagHasSample = false;
    diagWasAbnormal = false;
    diagPending = false;
    diagSuppressed = 0;
    diagHasConfig = false;
    diagLastConfigBitrateMbps = 0;
    diagLastConfigFps = 0;
    diagLastConfigCodec = kMediaCodecAuto;
    diagLastConfigChroma = kMediaChromaAuto;
}

void StreamClient::NetSession::logNetworkDiagnostics(uint64_t now, const Feedback& f) {
    if (!active)
        return;
    Candidate& c = *active;
    const uint64_t nacksNow = client.stats.nacksSent.load(std::memory_order_relaxed);
    const uint64_t backlogDropsNow = client.stats.backlogDrops.load(std::memory_order_relaxed);
    const uint64_t nacksDelta = nacksNow >= diagLastNacks ? nacksNow - diagLastNacks : 0;
    const uint64_t backlogDropsDelta =
        backlogDropsNow >= diagLastBacklogDrops ? backlogDropsNow - diagLastBacklogDrops : 0;
    const uint64_t keyReqDelta = diagKeyRequests >= diagLastKeyRequests ? diagKeyRequests - diagLastKeyRequests : 0;
    size_t queueFrames = 0;
    {
        std::lock_guard lk(client.queueMutex_);
        queueFrames = client.queue_.size();
    }
    uint32_t hostMaxMbps = 0;
    uint16_t hostMaxFps = 0;
    {
        std::lock_guard lk(client.mediaMutex_);
        if (client.mediaInfo_) {
            hostMaxMbps = client.mediaInfo_->maxBitrateMbps;
            hostMaxFps = client.mediaInfo_->maxFps;
        }
    }

    const uint64_t total = static_cast<uint64_t>(f.packetsReceived) + f.packetsLost;
    const uint32_t feedbackLossPermille =
        total ? static_cast<uint32_t>(std::min<uint64_t>(1000, static_cast<uint64_t>(f.packetsLost) * 1000 / total))
              : 0;
    // Use the raw feedback window loss for the loss state; the path-quality
    // estimate is logged separately as its own smoothed field.
    const int lossBand = feedbackLossPermille >= 100  ? 3
                         : feedbackLossPermille >= 40 ? 2
                         : feedbackLossPermille >= 10 ? 1
                                                      : 0;
    const int score = c.quality.score();
    const int qualityBand = c.quality.pongCount() == 0 ? 0 : score >= 800 ? 0 : score >= 600 ? 1 : score >= 300 ? 2 : 3;
    const int backlogBand = backlogDropsDelta > 0 || queueFrames >= 6 ? 2 : queueFrames >= 2 ? 1 : 0;
    const uint64_t basisRttUs = f.rttUs ? f.rttUs : c.quality.srttUs();
    const int latencyBand = f.latencyUs != 0 && basisRttUs != 0 && f.latencyUs > basisRttUs / 2 + 80'000 ? 1 : 0;
    const bool abnormal =
        lossBand > 0 || f.framesLost > 0 || nacksDelta > 0 || backlogBand > 0 || latencyBand > 0 || keyReqDelta > 0;
    const bool hasQualityIssue = qualityBand >= 2;
    const uint64_t gap = now >= diagLastSummaryUs ? now - diagLastSummaryUs : 0;

    bool due = false;
    const char* trigger = "state_change";
    if (!diagHasSample) {
        diagHasSample = true;
        if (abnormal || hasQualityIssue) {
            due = true;
            trigger = "initial";
        } else {
            diagLastQualityBand = qualityBand;
            diagLastLossBand = lossBand;
            diagLastBacklogBand = backlogBand;
            diagLastLatencyBand = latencyBand;
            diagWasAbnormal = abnormal;
            diagLastSummaryUs = now;
            diagLastNacks = nacksNow;
            diagLastBacklogDrops = backlogDropsNow;
            diagLastKeyRequests = diagKeyRequests;
            return;
        }
    } else {
        const bool bandChanged = qualityBand != diagLastQualityBand || lossBand != diagLastLossBand ||
                                 backlogBand != diagLastBacklogBand || latencyBand != diagLastLatencyBand ||
                                 abnormal != diagWasAbnormal;
        const bool newRepair = (nacksDelta > 0 || keyReqDelta > 0 || f.framesLost > 0) && !diagWasAbnormal;
        if (bandChanged || newRepair) {
            if (gap >= kNetDiagMinGapUs) {
                due = true;
                trigger = "state_change";
            } else {
                diagPending = true;
                ++diagSuppressed;
            }
        } else if (diagPending && gap >= kNetDiagMinGapUs) {
            due = true;
            trigger = "state_change";
        } else if (abnormal && gap >= kNetDiagPeriodicUs) {
            due = true;
            trigger = "burst_summary";
        }
    }
    if (!due)
        return;

    const char* qualityToken = qualityBand == 0   ? "good"
                               : qualityBand == 1 ? "fair"
                               : qualityBand == 2 ? "degraded"
                                                  : "poor";
    const char* lossToken = lossBand == 0 ? "clean" : lossBand == 1 ? "light" : lossBand == 2 ? "elevated" : "high";
    const char* backlogToken = backlogBand == 0 ? "clean" : backlogBand == 1 ? "queue" : "backlog";
    const char* latencyToken = latencyBand == 0 ? "normal" : "elevated";
    const bool hardIssue = lossBand > 0 || f.framesLost > 0 || backlogBand > 0 || latencyBand > 0;
    const char* stateToken = hardIssue         ? "degraded"
                             : abnormal        ? "activity"
                             : hasQualityIssue ? "quality_degraded"
                                               : "clean";
    std::string evidence;
    const auto addEvidence = [&](const char* token) {
        if (!evidence.empty())
            evidence.push_back('+');
        evidence += token;
    };
    if (lossBand >= 3)
        addEvidence("feedback_loss_high");
    else if (lossBand >= 2)
        addEvidence("feedback_loss_elevated");
    else if (lossBand >= 1)
        addEvidence("feedback_loss_light");
    if (f.framesLost > 0)
        addEvidence("frame_loss");
    if (nacksDelta > 0)
        addEvidence("nack_repair");
    if (keyReqDelta > 0)
        addEvidence("keyframe_request");
    if (backlogBand > 0)
        addEvidence("rx_backlog");
    if (backlogDropsDelta > 0)
        addEvidence("backlog_drop");
    if (latencyBand > 0)
        addEvidence("e2e_latency_elevated");
    if (hasQualityIssue)
        addEvidence("path_quality_degraded");
    if (evidence.empty())
        evidence = abnormal ? "activity" : "clean";

    const uint64_t spanMs =
        diagLastSummaryUs && now >= diagLastSummaryUs ? (now - diagLastSummaryUs) / 1000 : f.windowMs;
    remoteflash::log::info(
        "event=client_net_summary state=%s reason=%s trigger=%s path=%s candidate=%llu window_ms=%u span_ms=%llu "
        "fb_packets_rx=%u fb_packets_lost=%u fb_loss_permille=%u fb_frames_lost=%u fb_rtt_ms=%.1f "
        "fb_e2e_capture_to_decoded_ms=%.1f rtt_ms=%.1f srtt_ms=%.1f jitter_ms=%.1f path_loss_permille=%u "
        "quality_score=%d quality_state=%s loss_state=%s backlog_state=%s latency_state=%s rx_backlog_frames=%zu "
        "backlog_drops=%llu nacks=%llu key_requests=%llu requested_bitrate_cap_mbps=%u requested_fps_cap=%d "
        "host_max_bitrate_mbps=%u host_max_fps=%u suppressed=%u\n",
        stateToken, evidence.c_str(), trigger, clientPathToken(c.kind == Xport::Tcp, c.direct),
        static_cast<unsigned long long>(c.id), f.windowMs, static_cast<unsigned long long>(spanMs), f.packetsReceived,
        f.packetsLost, feedbackLossPermille, f.framesLost, static_cast<double>(f.rttUs) / 1000.0,
        static_cast<double>(f.latencyUs) / 1000.0, static_cast<double>(basisRttUs) / 1000.0,
        static_cast<double>(c.quality.srttUs()) / 1000.0, static_cast<double>(c.quality.jitterUs()) / 1000.0,
        c.quality.lossPermille(), score, qualityToken, lossToken, backlogToken, latencyToken, queueFrames,
        static_cast<unsigned long long>(backlogDropsDelta), static_cast<unsigned long long>(nacksDelta),
        static_cast<unsigned long long>(keyReqDelta), diagLastConfigBitrateMbps, diagLastConfigFps, hostMaxMbps,
        static_cast<unsigned>(hostMaxFps), diagSuppressed);

    diagLastSummaryUs = now;
    diagLastQualityBand = qualityBand;
    diagLastLossBand = lossBand;
    diagLastBacklogBand = backlogBand;
    diagLastLatencyBand = latencyBand;
    diagWasAbnormal = abnormal;
    diagPending = false;
    diagSuppressed = 0;
    diagLastNacks = nacksNow;
    diagLastBacklogDrops = backlogDropsNow;
    diagLastKeyRequests = diagKeyRequests;
}

bool StreamClient::NetSession::Transfer::applyResume(const FileResumeMsg& resume, uint64_t now) {
    if (resumeReceived)
        return false;
    hostHave.resize(words(chunkCount), 0);
    for (size_t b = 0; b < resume.bitmap.size(); ++b) {
        for (unsigned k = 0; k < 8; ++k) {
            const size_t idx = (static_cast<size_t>(resume.bitmapOffset) + b) * 8 + k;
            if ((resume.bitmap[b] & (1u << k)) && idx < chunkCount)
                hostHave[idx / 64] |= bit(static_cast<uint32_t>(idx));
        }
    }
    lastProgressUs = now;
    if (resume.last)
        buildOrderFromHostHave();
    return true;
}

// The transfer table replaces the single upload slot: uploads and downloads
// share one table, several run at a time and every one of them keeps its own
// state across a path switch or a reconnect.

bool StreamClient::NetSession::stageApp(Candidate& c, std::vector<uint8_t>& msg) {
    constexpr size_t kStagedAppMax = 64;
    constexpr size_t kStagedAppBytesMax = 256 * 1024;
    size_t bytes = msg.size();
    for (const auto& item : c.stagedApps)
        bytes += item.size();
    if (c.stagedApps.size() >= kStagedAppMax || bytes > kStagedAppBytesMax) {
        remoteflash::log::warn("client: staged application message overflow, dropping it\n");
        return false;
    }
    c.stagedApps.push_back(std::move(msg));
    return true;
}

void StreamClient::NetSession::replayStaged(Candidate& c) {
    if (&c != active || c.stagedApps.empty())
        return;
    auto staged = std::move(c.stagedApps);
    c.stagedApps.clear();
    for (auto& msg : staged) {
        if (c.drop || &c != active)
            return;
        dispatchReliable(c, msg);
    }
}

void StreamClient::NetSession::dispatchReliable(Candidate& c, std::vector<uint8_t>& msg, uint32_t messageId) {
    if (msg.empty())
        return;
    const auto type = static_cast<ReliableApp>(msg[0]);
    if (&c != active) {
        if (type == ReliableApp::SessionOpen || type == ReliableApp::AllowUpdate) {
            // handled below (SessionOpen only from the pending candidate)
        } else if ((type == ReliableApp::HostInfo || type == ReliableApp::MediaInfo) && &c == pending) {
            // accepted from the candidate that carries our SessionOpen
        } else if (&c == pending) {
            // Business traffic that beat the SessionOpen reply (or a path
            // switch's handover) is replayed once this candidate activates.
            stageApp(c, msg);
            return;
        } else {
            return;
        }
    }
    switch (type) {
    case ReliableApp::SessionOpen: {
        if (&c != pending)
            break;  // only the one submission's reply has meaning
        SessionOpenMsg open;
        if (!parseSessionOpen(msg, open)) {
            remoteflash::log::warn("client: malformed SessionOpen reply, ending session\n");
            client.run_ = false;
            break;
        }
        // Fresh epoch on this path: the host's reply is the initial snapshot
        // for a new session, even if this path carried an older one. MediaInfo
        // message ids at or below this reply id belong to the previous epoch;
        // a newer one that completed early is kept for activation.
        c.host.reset();
        c.stagedMedia = c.mediaInfoOrder.beginEpoch(messageId);
        const auto verdict = c.host.installInitial(open.caps, open.allow);
        if (verdict == NegotiationVerdict::ProtocolError) {
            remoteflash::log::warn("client: SessionOpen reply violates its own caps, ending session\n");
            client.run_ = false;
            break;
        }
        activateSession(c);
        break;
    }
    case ReliableApp::AllowUpdate: {
        AllowUpdateMsg upd;
        if (!parseAllowUpdate(msg, upd))
            break;  // malformed updates never touch state
        if (&c == active) {
            bool reset = false;
            const auto verdict = c.host.applyUpdate(upd.revision, upd.allow, reset);
            if (verdict == NegotiationVerdict::ProtocolError) {
                remoteflash::log::warn("client: invalid AllowUpdate from host, ending session\n");
                client.run_ = false;
                break;
            }
            if (reset) {
                c.clipPngRx.reset();
                c.clipPngTx.reset();
                c.ch.rtx.discardPayloadTag(static_cast<uint8_t>(ReliableApp::ClipUpdate));
                std::lock_guard lk(client.inputMutex_);
                client.opIn_.clear();
            }
            updateEffective();
            if (verdict == NegotiationVerdict::Installed)
                replayStaged(c);
        } else if (&c == pending) {
            if (!c.stagedAllow || upd.revision > c.stagedAllow->revision)
                c.stagedAllow = upd;  // newest wins; applied at activation
        }
        break;
    }
    case ReliableApp::ClipUpdate: {
        ClipUpdateMsg clip;
        if (!parseClipUpdate(msg, clip))
            break;
        const uint32_t eff = client.effectiveAllow_.load();
        const uint32_t bothCaps = myCaps & c.host.snapshot().caps;
        const bool png = clip.mode == static_cast<uint8_t>(ClipMode::Png);
        const bool files = clip.mode == static_cast<uint8_t>(ClipMode::Files);
        const bool html = clip.mode == static_cast<uint8_t>(ClipMode::Html);
        bool apply = true;
        uint8_t status = static_cast<uint8_t>(ClipStatus::Applied);
        const bool permitted = (eff & kCapClipFromHost) && (!png || (bothCaps & kCapClipPng)) &&
                               (!files || (bothCaps & kCapClipFiles)) && (!html || (bothCaps & kCapClipHtml));
        switch (classifyClipAuth(clip.auth, c.host.revision(), localAllowRev, permitted)) {
        case ClipAuthVerdict::Future:
            // The host's AllowUpdate can arrive in a later reliable message:
            // keep this version until that snapshot is installed.
            stageApp(c, msg);
            return;
        case ClipAuthVerdict::Stale:
            // Includes a receiver revision ahead of anything we issued: the
            // sender is working against authorization state we cannot honour.
            status = static_cast<uint8_t>(ClipStatus::Stale);
            apply = false;
            break;
        case ClipAuthVerdict::Denied:
            status = static_cast<uint8_t>(ClipStatus::Denied);
            apply = false;
            break;
        case ClipAuthVerdict::Apply: break;
        }
        bool pendingDuplicate = false;
        if (apply) {
            const uint8_t origin = ClipOrigin::Host;
            ClipStatus duplicate = ClipStatus::Applied;
            const auto verdict = classifyClipVersion({appliedClock, appliedOrigin, appliedStatus, appliedPending},
                                                     clip.clock, origin, duplicate);
            if (verdict == ClipVersionVerdict::Pending) {
                pendingDuplicate = true;
                apply = false;  // do not report Applied before the UI finishes
            } else if (verdict == ClipVersionVerdict::Duplicate) {
                status = static_cast<uint8_t>(duplicate);
                apply = false;
            } else if (verdict == ClipVersionVerdict::Stale) {
                status = static_cast<uint8_t>(ClipStatus::Stale);
                apply = false;
            } else {
                clipClock.observeRemote(clip.clock);
            }
            if (apply) {
                std::lock_guard cfgLock(client.cfgMutex_);
                if (!client.cfgClipboard_)
                    break;
                std::string data;
                if (png) {
                    auto completePng = c.clipPngRx.accept(clip);
                    if (!completePng)
                        break;
                    data = std::move(*completePng);
                } else {
                    c.clipPngRx.reset();
                    data.assign(reinterpret_cast<const char*>(clip.data.data()), clip.data.size());
                }
                appliedClock = clip.clock;
                appliedOrigin = origin;
                appliedStatus = static_cast<uint8_t>(ClipStatus::Applied);
                appliedPending = true;
                std::lock_guard lk(client.clipMutex_);
                if (png)
                    std::erase_if(client.clipIn_, [](const auto& update) {
                        return update.mode == static_cast<uint8_t>(ClipMode::Png);
                    });
                if (files) {
                    std::lock_guard fileLock(client.clipFilesMutex_);
                    client.lastIncomingFilesClock_ = clip.clock;
                    client.lastIncomingFiles_ = clip.files;
                } else {
                    std::shared_ptr<ClipFileBridge> oldBridge;
                    {
                        std::lock_guard fileLock(client.clipFilesMutex_);
                        client.lastIncomingFilesClock_ = 0;
                        client.lastIncomingFiles_.clear();
                        oldBridge = std::exchange(client.activeClipFileBridge_, nullptr);
                    }
                    if (oldBridge)
                        oldBridge->cancelAll();
                }
                IncomingClip incoming;
                incoming.clock = clip.clock;
                incoming.mode = clip.mode;
                incoming.data = std::move(data);
                incoming.files = std::move(clip.files);
                client.clipIn_.push_back(std::move(incoming));
                while (client.clipIn_.size() > 4)
                    client.clipIn_.pop_front();
                // Results come back after the UI applies the content.
                break;
            }
        }
        if (pendingDuplicate)
            break;  // the UI's result will be sent once; do not answer early
        uint8_t m[32];
        const size_t n = buildClipResult(m, clip.clock, static_cast<ClipStatus>(status));
        if (n)
            c.ch.rtx.queue({m, n});
        break;
    }
    case ReliableApp::ClipResult: {
        ClipResultMsg res;
        if (!parseClipResult(msg, res))
            break;
        std::lock_guard lk(client.resultMutex_);
        client.clipResults_.push_back(res);
        while (client.clipResults_.size() > 16)
            client.clipResults_.pop_front();
        break;
    }
    case ReliableApp::FileResult: {
        FileResultMsg res;
        if (!parseFileResult(msg, res))
            break;
        Transfer* t = findTransfer(res.fileId);
        if (!t || t->download || t->finished)
            break;
        if (res.part == kFileResultMetaPart) {
            if (res.status != static_cast<uint8_t>(FileStatus::Accepted)) {
                failTransfer(*t, "meta refused", kFileFailRejected);
                break;
            }
            if (!t->metaAccepted) {
                t->metaAccepted = true;
                t->metaQueued = false;
                t->lastProgressUs = nowUs();
                if (t->uploadFinished()) {
                    finishUploadIfDone(*t);
                    break;
                }
                if (!t->resumeReceived)
                    t->resumeDeadlineUs = nowUs() + kFileResumeWaitUs;
            }
            break;
        }
        if (res.status != static_cast<uint8_t>(FileStatus::Accepted)) {
            failTransfer(*t, "chunk failed",
                         res.status == static_cast<uint8_t>(FileStatus::Failed) ? kFileFailWrite : kFileFailRejected);
            break;
        }
        if (res.part < t->chunkCount) {
            t->markWritten(res.part);
            t->lastProgressUs = nowUs();
            client.setTransferProgress(t->id, t->done, t->size);
        }
        finishUploadIfDone(*t);
        break;
    }
    case ReliableApp::FileResume: {
        FileResumeMsg resume;
        if (!parseFileResume(msg, resume))
            break;
        Transfer* t = findTransfer(resume.fileId);
        if (!t || t->download || t->finished)
            break;
        if (t->applyResume(resume, nowUs())) {
            client.setTransferProgress(t->id, t->done, t->size);
            finishUploadIfDone(*t);
        }
        break;
    }
    case ReliableApp::FileGetMeta: handleFileGetMeta(msg); break;
    case ReliableApp::FileData: handleFileData(msg); break;
    case ReliableApp::FileVerifyResult: handleFileVerifyResult(msg); break;
    case ReliableApp::ClipFilePull: handleClipFilePull(c, msg); break;
    case ReliableApp::DirListResult: handleDirListResult(msg); break;
    case ReliableApp::FileOpResult: handleFileOpResult(msg); break;
    case ReliableApp::VirtualDisplayResult: {
        VirtualDisplayResultMsg result;
        if (!readVirtualDisplayResult(msg, result))
            break;
        std::lock_guard lk(client.displayMutex_);
        auto& ids = client.displayOutstanding_;
        const auto it = std::find(ids.begin(), ids.end(), result.requestId);
        if (it == ids.end())
            break;
        // Pending also completes this request. A retry uses a fresh id.
        ids.erase(it);
        client.displayResults_.push_back(result);
        if (client.displayResults_.size() > 32)
            client.displayResults_.pop_front();
        break;
    }
    case ReliableApp::MonitorListResult: {
        MonitorListResultMsg result;
        if (!readMonitorListResult(msg, result))
            break;
        std::lock_guard lk(client.displayMutex_);
        auto& ids = client.monitorListOutstanding_;
        const auto it = std::find(ids.begin(), ids.end(), result.requestId);
        if (it == ids.end())
            break;
        ids.erase(it);
        StreamClient::MonitorListing listing;
        listing.requestId = result.requestId;
        listing.status = static_cast<uint8_t>(result.status);
        for (auto& entry : result.monitors) {
            StreamClient::RemoteMonitor monitor;
            monitor.index = entry.index;
            monitor.flags = entry.flags;
            monitor.width = entry.width;
            monitor.height = entry.height;
            monitor.left = entry.left;
            monitor.top = entry.top;
            monitor.right = entry.right;
            monitor.bottom = entry.bottom;
            monitor.name = std::move(entry.name);
            listing.monitors.push_back(std::move(monitor));
        }
        client.monitorListResult_ = std::move(listing);
        break;
    }
    case ReliableApp::MonitorSwitchResult: {
        MonitorSwitchResultMsg result;
        if (!readMonitorSwitchResult(msg, result))
            break;
        std::lock_guard lk(client.displayMutex_);
        auto& ids = client.monitorSwitchOutstanding_;
        const auto it = std::find(ids.begin(), ids.end(), result.requestId);
        if (it == ids.end())
            break;
        ids.erase(it);
        client.monitorSwitchResults_.push_back(result);
        if (client.monitorSwitchResults_.size() > 16)
            client.monitorSwitchResults_.pop_front();
        break;
    }
    case ReliableApp::ReconnectCredential: {
        ReconnectCredentialMsg cred;
        if (!parseReconnectCredential(msg, cred))
            break;
        client.noteReconnectCredential(cred.credential, cred.ttlSec);
        // Later handshakes in this epoch (path switches, host restarts) use the
        // credential immediately. The user password stays untouched for the
        // next start() decision.
        credential = std::move(cred.credential);
        break;
    }
    case ReliableApp::PasteResult: {
        PasteResultMsg pr;
        if (!parsePasteResult(msg, pr))
            break;
        std::lock_guard lk(client.resultMutex_);
        client.pasteIn_.push_back({pr.seq, static_cast<PasteStatus>(pr.status)});
        while (client.pasteIn_.size() > 16)
            client.pasteIn_.pop_front();
        break;
    }
    case ReliableApp::MediaInfo: {
        MediaInfoMsg info;
        if (!parseMediaInfo(msg, info))
            break;
        if (&c == pending && &c != active) {
            if (c.mediaInfoOrder.stage(messageId, info))
                c.stagedMedia = info;
            break;
        }
        bool policyChanged = false;
        if (!c.mediaInfoOrder.accept(messageId, info, policyChanged))
            break;  // older reliable completion: keep the newer policy snapshot
        {
            std::lock_guard lk(client.mediaMutex_);
            client.mediaInfo_ = info;
        }
        if (policyChanged)
            updateEffective();
        remoteflash::log::info(
            "event=host_media_limits max_fps=%u max_bitrate_mbps=%u max_video_kbps=%u codec_caps=0x%x "
            "chroma_caps=0x%x policy_options=0x%x\n",
            static_cast<unsigned>(info.maxFps), static_cast<unsigned>(info.maxBitrateMbps), info.maxVideoKbps,
            static_cast<unsigned>(info.codecCaps), static_cast<unsigned>(info.chromaCaps),
            static_cast<unsigned>(info.policyOptions));
        break;
    }
    case ReliableApp::HostStatus: {
        HostStatusMsg status;
        if (&c == active && parseHostStatus(msg, status)) {
            std::lock_guard lk(client.runtimeMutex_);
            storeHostStatus(client.runtimeInfo_.hostStatus, client.runtimeInfo_.hostStatusReceivedUs, status, nowUs());
        }
        break;
    }
    case ReliableApp::HostInfo: {
        HostInfoMsg info;
        if (!parseHostInfo(msg, info))
            break;
        {
            std::lock_guard lk(client.runtimeMutex_);
            client.runtimeInfo_.hostVersion = info.version;
            client.runtimeInfo_.hostCapture = info.capture;
            client.runtimeInfo_.hostEncoder = info.encoder;
            client.runtimeInfo_.hostIp = info.hostIp;
        }
        remoteflash::log::info("client: host info v%s, capture=%s, encoder=%s, ip=%s\n", info.version.c_str(),
                               info.capture.c_str(), info.encoder.c_str(), info.hostIp.c_str());
        break;
    }
    default: break;  // tx-only tags never arrive inbound
    }
}

void StreamClient::NetSession::pumpActiveSession(uint64_t now) {
    if (!active || !active->ch.encrypted) {
        // Never replay pre-session input once the channel is down: it may
        // contain secrets typed into the wrong window.
        std::lock_guard lk(client.inputMutex_);
        client.opIn_.clear();
        std::lock_guard lk2(client.moveMutex_);
        client.moveDirty_ = false;
        return;
    }
    Candidate& c = *active;
    if (c.quiet)
        return;  // a path being handed over carries no application traffic

    // ------------------------------------------------------------------
    // Active-session business, in priority order (§2: input ahead of
    // everything, then authorization/config, clipboard, files).
    // ------------------------------------------------------------------

    // Recompute only the permissions whose settings changed; file permissions
    // are part of computeAllow and survive either toggle.
    bool clipNow = false;
    uint64_t clipGeneration;
    {
        std::lock_guard lk(client.cfgMutex_);
        clipNow = client.cfgClipboard_;
        clipGeneration = client.cfgClipGeneration_;
    }
    constexpr auto clipBits = kCapClipToHost | kCapClipFromHost | kCapPasteVersioned;
    constexpr auto inputBits = kCapKeyPhysical | kCapTextEdit | kCapPointer;
    const bool watch = watchModeNow();
    const bool fileOnly = client.fileTransferOnly_.load();
    const auto maskAllow = [&](uint32_t allow) {
        if (fileOnly)
            allow &= ~clipBits;
        if (watch)
            allow &= ~(inputBits | clipBits);
        return allow;
    };
    uint32_t nextAllow = maskAllow(localAllow);
    if (clipGeneration != clipSeenGeneration) {
        clipSeenGeneration = clipGeneration;
        clipboardOn = clipNow;
        nextAllow = (nextAllow & ~clipBits) | (maskAllow(computeAllow()) & clipBits);
    }
    if (watch != watchModeApplied || fileOnly != fileOnlyApplied) {
        // Watch and file-only modes are native authorization changes, not
        // just UI suppression: revoke the removed bits in a new revision.
        nextAllow = (nextAllow & ~(inputBits | clipBits)) | (maskAllow(computeAllow()) & (inputBits | clipBits));
        watchModeApplied = watch;
        fileOnlyApplied = fileOnly;
    }
    const bool displayCapable = (c.host.snapshot().caps & (kCapVirtualDisplay | kCapMonitorSwitch)) != 0;
    if (displayCapable) {
        constexpr auto control = kCapKeyPhysical | kCapPointer;
        std::erase_if(displayTx, [&](uint32_t id) { return !c.ch.rtx.pending(id); });
        if (displayAllowTx && !c.ch.rtx.pending(*displayAllowTx))
            displayAllowTx.reset();
        // The host revokes ownership on a falling permission, even while Add
        // is busy. Never let a higher revision overtake that edge on UDP.
        // Keep retransmitting older Adds until the host has seen them under
        // either the old or the revoked permissions, before restoring control.
        std::lock_guard lk(client.displayMutex_);
        if (client.displayWatch_ || client.displayRevoke_) {
            nextAllow &= ~control;
        } else if (!allowPending && !displayAllowTx && displayTx.empty()) {
            nextAllow |= maskAllow(computeAllow()) & control;
        }
    }
    if (nextAllow != localAllow) {
        c.clipPngTx.reset();
        c.clipPngRx.reset();
        c.ch.rtx.discardPayloadTag(static_cast<uint8_t>(ReliableApp::ClipUpdate));
        ++localAllowRev;
        localAllow = nextAllow;
        uint8_t m[24];
        const size_t n = buildAllowUpdate(m, localAllowRev, localAllow);
        if (n)
            allowPending = std::vector<uint8_t>(m, m + n);
        // ANY revision change resets held input state on both sides.
        std::lock_guard lk(client.inputMutex_);
        client.opIn_.clear();
        updateEffective();
    }

    // Media config on change.
    uint64_t gen;
    {
        std::lock_guard lk(client.cfgMutex_);
        gen = client.cfgGeneration_;
    }
    if (gen != cfgSeenGeneration) {
        uint32_t mbps;
        int fps;
        uint8_t codec, chroma;
        {
            std::lock_guard lk(client.cfgMutex_);
            mbps = client.cfgBitrateMbps_;
            fps = client.cfgFps_;
            codec = client.cfgCodec_;
            chroma = client.cfgChroma_;
        }
        if (!configPending) {
            SessionConfigMsg cfg{configRev + 1, mbps, static_cast<uint16_t>(fps), codec, chroma};
            uint8_t m[32];
            const size_t n = buildSessionConfig(m, cfg);
            if (n) {
                configPending = std::vector<uint8_t>(m, m + n);
                configPendingGeneration = gen;
                const bool changed = !diagHasConfig || mbps != diagLastConfigBitrateMbps || fps != diagLastConfigFps ||
                                     codec != diagLastConfigCodec || chroma != diagLastConfigChroma;
                if (changed) {
                    uint32_t hostMaxMbps = 0;
                    uint16_t hostMaxFps = 0;
                    {
                        std::lock_guard lk(client.mediaMutex_);
                        if (client.mediaInfo_) {
                            hostMaxMbps = client.mediaInfo_->maxBitrateMbps;
                            hostMaxFps = client.mediaInfo_->maxFps;
                        }
                    }
                    remoteflash::log::info(
                        "event=client_media_config trigger=config_request from_bitrate_cap_mbps=%u "
                        "to_bitrate_cap_mbps=%u from_fps_cap=%d to_fps_cap=%d from_codec=%u to_codec=%u "
                        "from_chroma=%u to_chroma=%u host_max_bitrate_mbps=%u host_max_fps=%u\n",
                        diagLastConfigBitrateMbps, mbps, diagLastConfigFps, fps,
                        static_cast<unsigned>(diagLastConfigCodec), static_cast<unsigned>(codec),
                        static_cast<unsigned>(diagLastConfigChroma), static_cast<unsigned>(chroma), hostMaxMbps,
                        static_cast<unsigned>(hostMaxFps));
                    diagHasConfig = true;
                    diagLastConfigBitrateMbps = mbps;
                    diagLastConfigFps = fps;
                    diagLastConfigCodec = codec;
                    diagLastConfigChroma = chroma;
                }
            }
        }
        if (configPending && c.ch.rtx.queue(*configPending)) {
            ++configRev;
            cfgSeenGeneration = configPendingGeneration;
            configPending.reset();
        }
    }

    // The single SessionOpen and the activation-time AllowUpdate ride the
    // reliable window as soon as it frees.
    if (pending == &c && openPending && c.ch.rtx.queue(*openPending))
        openPending.reset();
    if (allowPending) {
        if (const auto id = c.ch.rtx.queue(*allowPending)) {
            if (displayCapable)
                displayAllowTx = id;
            allowPending.reset();
        }
    }

    pumpInput(c);

    if (displayCapable && !allowPending && !displayAllowTx) {
        std::lock_guard lk(client.displayMutex_);
        if (client.displayAllowed_ && !client.displayWatch_ && !client.displayRevoke_ &&
            !client.displayRequests_.empty()) {
            uint8_t bytes[6];
            const auto n = writeVirtualDisplayRequest(bytes, client.displayRequests_.front());
            if (const auto id = c.ch.rtx.queue({bytes, n})) {
                displayTx.push_back(*id);
                client.displayRequests_.pop_front();
            }
        }
        if (client.monitorAllowed_ && !client.displayWatch_ && !client.displayRevoke_) {
            if (!client.monitorListRequests_.empty()) {
                uint8_t bytes[5];
                const auto n = writeMonitorListRequest(bytes, client.monitorListRequests_.front());
                if (n && c.ch.rtx.queue({bytes, n}))
                    client.monitorListRequests_.pop_front();
            }
            if (!client.monitorSwitchRequests_.empty()) {
                uint8_t bytes[6];
                const auto n = writeMonitorSwitchRequest(bytes, client.monitorSwitchRequests_.front());
                if (n && c.ch.rtx.queue({bytes, n}))
                    client.monitorSwitchRequests_.pop_front();
            }
        }
    }

    // Clipboard publishes and UI-confirmed results.
    {
        const AllowAuth auth{localAllowRev, c.host.revision()};
        if (clipboardOn && (client.effectiveAllow_.load() & kCapClipToHost)) {
            {
                std::lock_guard lk(client.clipMutex_);
                if (!client.clipOut_.empty() && c.ch.rtx.inFlight() < 6) {
                    auto item = std::move(client.clipOut_.front());
                    client.clipOut_.pop_front();
                    const bool files = item.mode == static_cast<uint8_t>(ClipMode::Files);
                    if (files && !(c.host.snapshot().caps & kCapClipFiles)) {
                        // A host without clipboard-file support (other
                        // platforms or a managed host) gets this version
                        // dropped instead of killing the session.
                    } else {
                        const uint64_t clock = clipClock.publish();
                        client.clipPublishClock_.store(clock);
                        c.clipPngTx.reset();
                        const auto queueUpdate = [&](ClipMode mode, const std::string& data) {
                            std::vector<uint8_t> m(1 + kAllowAuthSize + 8 + 1 + data.size());
                            const uint8_t* bytes = reinterpret_cast<const uint8_t*>(data.data());
                            const size_t n = buildClipUpdate(m, auth, clock, mode, {bytes, data.size()});
                            if (n)
                                c.ch.rtx.queue({m.data(), n});
                        };
                        if (files) {
                            if (item.files.size() == item.localPaths.size() && !item.files.empty()) {
                                publishedClipFilesClock = clock;
                                publishedClipFiles = std::move(item.files);
                                publishedClipPaths = std::move(item.localPaths);
                                publishedClipFilesValid = true;
                                queueUpdate(ClipMode::Files, item.data);
                            }
                        } else {
                            publishedClipFilesValid = false;
                            publishedClipFilesClock = 0;
                            publishedClipFiles.clear();
                            publishedClipPaths.clear();
                            if (item.mode == static_cast<uint8_t>(ClipMode::Png)) {
                                if (c.host.snapshot().caps & kCapClipPng)
                                    c.clipPngTx.begin(clock, auth, std::move(item.data));
                            } else {
                                queueUpdate(static_cast<ClipMode>(item.mode), item.data);
                            }
                        }
                    }
                }
            }
            c.clipPngTx.pump(c.ch.rtx, auth);
        }
        std::vector<uint8_t> res;
        bool haveRes = false;
        {
            std::lock_guard lk(client.resultMutex_);
            if (!client.clipResultOut_.empty()) {
                res = std::move(client.clipResultOut_.front());
                client.clipResultOut_.pop_front();
                haveRes = true;
            }
        }
        if (haveRes) {
            // Keep the repeated-result memory truthful for redelivered
            // versions of the same clock.
            if (res.size() == 1 + kClipResultBodySize) {
                ByteReader rr(res);
                rr.get<uint8_t>();
                const uint64_t clk = rr.get<uint64_t>();
                const uint8_t st = rr.get<uint8_t>();
                if (rr.ok() && clk == appliedClock) {
                    appliedStatus = st;
                    appliedPending = false;
                }
            }
            c.ch.rtx.queue(res);
        }
    }

    // File traffic: the directory listings and the host-side file operations.
    // They share the reliable window with input and clipboard, so they stay
    // inside a small in-flight budget. The transfers themselves are pumped
    // by housekeeping() after this function.
    pumpDirList(c, now);
    pumpFileOps(c, now);

    // Reliable emission: UDP retransmits until acked; TCP sends each
    // fragment once and relies on the transport.
    pumpReliable(c, now);
    if (now - lastReliableSweepUs > 5'000'000) {
        lastReliableSweepUs = now;
        c.ch.rrx.sweep(now);
    }

    pumpPointerMove(c);

    // Loss recovery: UDP only; TCP transport already recovered delivery.
    if (c.kind == Xport::Udp) {
        const int64_t rtt = client.stats.rttUs.load();
        // Before the first Pong sample, assume a slow enough path that one
        // NACK round trip is not shorter than the frame timeout.
        const uint64_t rttHint = rtt > 0 ? static_cast<uint64_t>(rtt) : 60'000;
        const uint64_t frameTimeoutUs = std::clamp<uint64_t>(rttHint + 15'000, 20'000, 80'000);
        reassembler.expire(now, frameTimeoutUs);
        client.stats.lossEvents = reassembler.lossEvents();
        std::vector<NackRequest> nacks;
        reassembler.collectNacks(now, rttHint, nacks);
        for (const auto& req : nacks)
            if (sendMessage(c, Nack{req.frameId, req.fragCount, req.bitmap}))
                ++client.stats.nacksSent;
    }

    // Feedback every 500 ms; TCP reports keep the loss counters at zero.
    if (now - feedbackWindowStartUs >= 500'000) {
        Feedback f;
        f.windowMs = static_cast<uint32_t>((now - feedbackWindowStartUs) / 1000);
        f.packetsReceived = static_cast<uint32_t>(feedbackReceived);
        f.packetsLost = c.kind == Xport::Udp ? static_cast<uint32_t>(feedbackLost) : 0;
        const uint64_t losses = reassembler.lossEvents();
        f.framesLost = static_cast<uint32_t>(losses - feedbackLossBase);
        const int64_t rtt = client.stats.rttUs.load();
        f.rttUs = rtt > 0 ? static_cast<uint32_t>(rtt) : 0;
        // Clock-offset estimation needs a few low-noise RTT samples; until
        // then report latency as unknown rather than a fake congestion spike.
        f.latencyUs = pongSamples >= 3 ? static_cast<uint32_t>(client.stats.currentDecodedLatencyUs.load()) : 0;
        sendMessage(c, f);
        logNetworkDiagnostics(now, f);
        c.quality.noteMediaLoss(static_cast<uint32_t>(feedbackLost), static_cast<uint32_t>(feedbackReceived));
        feedbackWindowStartUs = now;
        feedbackReceived = feedbackLost = 0;
        feedbackLossBase = losses;
    }

    // Full-load path probe: an activated UDP session stuck without a
    // first frame while small packets still flow.
    if (c.kind == Xport::Udp && !firstFrameSeen && !pathProbe.running && !udpMediaStalled &&
        switchPhase == SwitchPhase::None && now - activatedAtUs > 2'000'000 && now - c.lastValidUs < 2'000'000 &&
        now > probeCooldownUs) {
        pathProbe.running = true;
        pathProbe.fullFailRounds = 0;
        pathProbe.id = 0;
    }
    if (pathProbe.running) {
        if (pathProbe.id == 0) {
            pathProbe.id =
                (static_cast<uint64_t>(cryptoRandomUniform(0x7FFFFFFFu)) << 32) | cryptoRandomUniform(0xFFFFFFFFu);
            if (pathProbe.id == 0)
                pathProbe.id = 1;
            pathProbe.sentAtUs = now;
            const int64_t rtt = client.stats.rttUs.load();
            pathProbe.waitUs = std::max<uint64_t>(500'000, 3 * std::max<int64_t>(rtt, 0));
            pathProbe.sawSent = false;
            pathProbe.sawData = false;
            sendMessage(c, ProbeRequestMsg{pathProbe.id});
        } else if (pathProbe.sawData) {
            pathProbe.running = false;
            remoteflash::log::info(
                "event=path_probe result=ok action=close reason=probe_data_delivered path=%s candidate=%llu "
                "rtt_ms=%.1f jitter_ms=%.1f loss_permille=%u quality_score=%d\n",
                clientPathToken(c.kind == Xport::Tcp, c.direct), static_cast<unsigned long long>(c.id),
                static_cast<double>(c.quality.srttUs()) / 1000.0, static_cast<double>(c.quality.jitterUs()) / 1000.0,
                c.quality.lossPermille(), c.quality.score());
        } else if (now - pathProbe.sentAtUs >= pathProbe.waitUs) {
            if (!pathProbe.sawSent) {
                // Small packets are failing too: an ordinary outage, not
                // a full-load verdict. The auth-timeout path handles it.
                pathProbe.running = false;
                remoteflash::log::warn(
                    "event=path_probe result=inconclusive reason=probe_sent_not_seen path=%s candidate=%llu\n",
                    clientPathToken(c.kind == Xport::Tcp, c.direct), static_cast<unsigned long long>(c.id));
            } else if (++pathProbe.fullFailRounds >= 3) {
                pathProbe.running = false;
                if (tcpPlaneEnabled)
                    requestTcpFailover("full-load udp delivery failed 3 rounds");
                else
                    probeCooldownUs = now + 30'000'000;
            } else {
                pathProbe.id = 0;  // next round, fresh id
            }
        }
    }
}

// ---------------------------------------------------------------------------
// File transfers, directory listings and host-side file operations
// ---------------------------------------------------------------------------

void StreamClient::NetSession::finishUploadIfDone(Transfer& t) {
    if (t.uploadFinished() && t.verify.onProgress(true) == UploadVerifyState::Action::Finish)
        finishTransfer(t);
}

StreamClient::NetSession::Transfer* StreamClient::NetSession::findTransfer(uint32_t id) {
    for (auto& t : transfers_) {
        if (t->id == id)
            return t.get();
    }
    return nullptr;
}

void StreamClient::NetSession::publishTransferState(Transfer& t) {
    client.setTransferState(t.id, t.rowState(), t.fail);
}

void StreamClient::NetSession::finishTransfer(Transfer& t) {
    if (t.finished)
        return;
    if (t.download) {
        if (t.localOpen) {
            t.out.close();
            t.localOpen = false;
        }
        // The destination is only replaced once the file is complete: a
        // download that fails or is cancelled must not destroy what the user
        // already had at that path.
        if (!t.partPath.empty()) {
            std::error_code ec;
            std::filesystem::rename(pathFromUtf8(t.partPath), pathFromUtf8(t.localPath), ec);
            if (ec) {
                // A locked or replaced destination can still refuse the
                // rename; copying keeps the finished data.
                std::error_code copyEc;
                std::filesystem::copy_file(pathFromUtf8(t.partPath), pathFromUtf8(t.localPath),
                                           std::filesystem::copy_options::overwrite_existing, copyEc);
                std::error_code removeEc;
                std::filesystem::remove(pathFromUtf8(t.partPath), removeEc);
                if (copyEc) {
                    failTransfer(t, "cannot move the finished download into place", kFileFailLocalWrite);
                    return;
                }
            }
            t.partPath.clear();
        }
        if (t.clipboardGet && t.clipBridge)
            t.clipBridge->complete(t.clipIndex, t.localPath);
    }
    t.finished = true;
    t.done = t.download ? t.fileSize : t.size;
    if (t.download) {
        remoteflash::log::info("file transfer: download %u complete (%llu bytes)\n", t.id,
                               static_cast<unsigned long long>(t.done));
    } else {
        t.in.close();
        remoteflash::log::info("file transfer: upload %u complete (%llu bytes)\n", t.id,
                               static_cast<unsigned long long>(t.done));
    }
    client.setTransferProgress(t.id, t.done, t.size);
    publishTransferState(t);
}

void StreamClient::NetSession::failTransfer(Transfer& t, const char* why, int fail) {
    if (t.finished)
        return;
    t.finished = true;
    t.failed = true;
    t.fail = fail;
    // Client logs stay free of local and remote file names/paths.
    remoteflash::log::warn("file transfer: transfer %u failed (%s)\n", t.id, why);
    if (t.download) {
        // A failed download leaves no half file behind - but only the file
        // this transfer created: the destination itself is never touched
        // before the download is complete.
        if (t.localOpen) {
            t.out.close();
            t.localOpen = false;
        }
        if (!t.partPath.empty()) {
            std::error_code ec;
            std::filesystem::remove(pathFromUtf8(t.partPath), ec);
            t.partPath.clear();
        }
        if (t.clipboardGet && t.clipBridge)
            t.clipBridge->fail(t.clipIndex);
    } else {
        t.in.close();
        if (!t.clipboardUpload)
            client.fileFailReason.store(fail);
    }
    publishTransferState(t);
}

void StreamClient::NetSession::cancelTransferNow(Transfer& t) {
    if (t.finished)
        return;
    t.finished = true;
    t.cancelled = true;
    if (active && active->ch.encrypted) {
        // The host removes its partial file when the transfer is cancelled.
        sendFileCtl(*active, t.id, FileCtlAction::Cancel);
    }
    if (t.download) {
        if (t.localOpen) {
            t.out.close();
            t.localOpen = false;
        }
        if (!t.partPath.empty()) {
            std::error_code ec;
            std::filesystem::remove(pathFromUtf8(t.partPath), ec);
            t.partPath.clear();
        }
        if (t.clipboardGet && t.clipBridge)
            t.clipBridge->fail(t.clipIndex);
    } else {
        t.in.close();
    }
    publishTransferState(t);
}

void StreamClient::NetSession::sweepFinishedTransfers() {
    // The row in the shared table keeps the final state until the UI clears
    // it; the heavy state (file handles, chunk bitmaps) goes away here.
    std::erase_if(transfers_, [](const std::unique_ptr<Transfer>& t) { return t->finished; });
}

void StreamClient::NetSession::collectTransferCommands(uint64_t now) {
    std::deque<StreamClient::TransferCommand> cmds;
    {
        std::lock_guard lk(client.fileBrowserMutex_);
        cmds.swap(client.transferCommands_);
    }
    for (const auto& cmd : cmds) {
        Transfer* t = findTransfer(cmd.id);
        if (!t) {
            // The transfer never started: the command only touches the row.
            if (cmd.action == static_cast<uint8_t>(FileCtlAction::Cancel))
                client.setTransferState(cmd.id, StreamClient::kTransferCancelled, kFileFailNone);
            continue;
        }
        switch (cmd.action) {
        case static_cast<uint8_t>(FileCtlAction::Pause):
            t->paused = true;
            if (t->download && active && active->ch.encrypted)
                sendFileCtl(*active, t->id, FileCtlAction::Pause);
            publishTransferState(*t);
            break;
        case static_cast<uint8_t>(FileCtlAction::Resume):
            t->paused = false;
            t->lastProgressUs = now;
            publishTransferState(*t);
            if (t->download) {
                if (active && active->ch.encrypted) {
                    sendFileCtl(*active, t->id, FileCtlAction::Resume);
                } else {
                    // No session: the next one asks for the file again.
                    t->getSent = false;
                }
            }
            break;
        case static_cast<uint8_t>(FileCtlAction::Cancel): cancelTransferNow(*t); break;
        default: break;
        }
    }
}

void StreamClient::NetSession::collectNewTransfers(uint64_t now) {
    // The legacy path queue (sendFile) feeds the same transfer table.
    std::string legacy;
    {
        std::lock_guard lk(client.fileMutex_);
        if (!client.fileQueue_.empty()) {
            legacy = std::move(client.fileQueue_.front());
            client.fileQueue_.pop_front();
        }
    }
    if (!legacy.empty()) {
        std::lock_guard lk(client.fileBrowserMutex_);
        const uint32_t id = client.allocTransferId();
        StreamClient::TransferRow row;
        row.id = id;
        row.state = StreamClient::kTransferQueued;
        row.localPath = legacy;
        row.name = pathToUtf8(pathFromUtf8(legacy).filename());
        if (row.name.size() > kFileMetaMaxName)
            row.name.resize(kFileMetaMaxName);
        client.transferRows_.push_back(std::move(row));
    }
    // The rows the UI created with startUpload / startDownload.
    std::vector<std::pair<uint32_t, bool>> wanted;
    {
        std::lock_guard lk(client.fileBrowserMutex_);
        for (const auto& r : client.transferRows_) {
            if (r.state == StreamClient::kTransferQueued)
                wanted.emplace_back(r.id, r.download);
        }
    }
    for (const auto& [wantedId, download] : wanted) {
        if (findTransfer(wantedId))
            continue;
        auto t = std::make_unique<Transfer>();
        t->id = wantedId;
        t->download = download;
        t->lastProgressUs = now;
        {
            std::lock_guard lk(client.fileBrowserMutex_);
            for (const auto& r : client.transferRows_) {
                if (r.id != wantedId)
                    continue;
                t->localPath = r.localPath;
                t->remotePath = r.remotePath;
                t->name = r.name;
                break;
            }
        }
        transfers_.push_back(std::move(t));
    }
}

bool StreamClient::NetSession::openUploadFile(Transfer& t) {
    if (t.started)
        return true;
    std::ifstream in(pathFromUtf8(t.localPath), std::ios::binary | std::ios::ate);
    if (!in)
        return false;
    t.in = std::move(in);
    const std::streamoff end = t.in.tellg();
    t.size = end > 0 ? static_cast<uint64_t>(end) : 0;
    if (t.clipboardUpload && t.size != t.clipExpectedSize)
        return false;
    // Hash the source before its metadata is sent so the host can verify the
    // bytes. Clipboard staging uploads skip it: the host already knows the
    // exact descriptor and only needs the bytes for a paste stream, and
    // clipboard staging keeps the hash optional.
    t.verify = {};
    if (!t.clipboardUpload) {
        FileHasher hasher;
        std::array<char, 1024 * 1024> buf{};
        t.in.seekg(0);
        while (t.in) {
            t.in.read(buf.data(), static_cast<std::streamsize>(buf.size()));
            const auto got = t.in.gcount();
            if (got > 0)
                hasher.update({reinterpret_cast<const uint8_t*>(buf.data()), static_cast<size_t>(got)});
        }
        if (!t.in.eof()) {
            t.in.clear();
            return false;
        }
        const CryptoKey digest = hasher.finish();
        std::copy_n(digest.begin(), t.hash.size(), t.hash.begin());
        t.verify.hashSent = true;
    }
    t.in.clear();
    t.in.seekg(0);
    t.chunkCount = t.size == 0 ? 0 : static_cast<uint32_t>((t.size + kFileChunkSize - 1) / kFileChunkSize);
    if (t.name.empty())
        t.name = pathToUtf8(pathFromUtf8(t.localPath).filename());
    if (t.name.size() > kFileMetaMaxName)
        t.name.resize(kFileMetaMaxName);
    t.written.assign(Transfer::words(t.chunkCount), 0);
    t.hostHave.assign(Transfer::words(t.chunkCount), 0);
    t.started = true;
    client.setTransferProgress(t.id, 0, t.size);
    remoteflash::log::info("file transfer: upload %u starting (%llu bytes, %u chunks)\n", t.id,
                           static_cast<unsigned long long>(t.size), t.chunkCount);
    return true;
}

bool StreamClient::NetSession::openDownloadFile(Transfer& t) {
    if (t.localOpen)
        return true;
    // The download writes next to its destination and only replaces it when
    // the file is complete, so a failure or a cancel cannot destroy a file the
    // user already had at that path. The part file is created first because
    // fstream's in|out mode needs an existing file; truncating it also makes a
    // restart of the same transfer start from zero.
    if (pathFromUtf8(t.localPath).empty())
        return false;
    t.partPath = t.localPath + ".part";
    const std::filesystem::path partPath = pathFromUtf8(t.partPath);
    if (partPath.empty())
        return false;
    if (t.clipboardGet) {
        std::error_code ec;
        std::filesystem::create_directories(partPath.parent_path(), ec);
        if (ec)
            return false;
    }
    {
        std::ofstream create(partPath, std::ios::binary | std::ios::trunc);
        if (!create)
            return false;
    }
    t.out.open(partPath, std::ios::binary | std::ios::in | std::ios::out);
    if (!t.out)
        return false;
    t.localOpen = true;
    remoteflash::log::info("file transfer: download %u starting\n", t.id);
    return true;
}

void StreamClient::NetSession::promoteTransfers(Candidate& c, uint64_t now, uint32_t perms) {
    (void)c;
    size_t activeCount = 0;
    for (const auto& t : transfers_) {
        if (t->activeSlot)
            ++activeCount;
    }
    for (auto& up : transfers_) {
        if (activeCount >= StreamClient::kMaxParallelTransfers)
            break;
        Transfer& t = *up;
        if (t.activeSlot || t.paused || t.finished)
            continue;
        // Without the permission bit the host would refuse the request
        // anyway: answer locally instead of leaving the UI waiting for a
        // reply that never comes. Clipboard transfers are gated by the
        // corresponding clipboard permission instead of file browsing.
        const uint32_t need = t.download ? (t.clipboardGet ? kCapClipFromHost : kCapFileBrowse)
                                         : (t.clipboardUpload ? kCapClipToHost : kCapFileUpload);
        if ((perms & need) == 0) {
            failTransfer(t, "the host does not allow this transfer", kFileFailRejected);
            continue;
        }
        const bool ok = t.download ? openDownloadFile(t) : openUploadFile(t);
        if (!ok) {
            failTransfer(t, t.download ? "cannot open the destination" : "cannot open the source",
                         t.download ? kFileFailLocalWrite : kFileFailOpen);
            continue;
        }
        t.activeSlot = true;
        t.lastProgressUs = now;
        ++activeCount;
        publishTransferState(t);
        if (!t.download && !t.clipboardUpload) {
            // The legacy atomics follow the first active upload.
            client.fileFailReason.store(kFileFailNone);
            client.fileBytesDone.store(0);
            client.fileBytesTotal.store(t.size);
            std::lock_guard lk(client.fileMutex_);
            client.fileActiveName_ = t.name;
        }
    }
}

void StreamClient::NetSession::pumpUpload(Candidate& c, Transfer& t, uint64_t now) {
    if (t.paused)
        return;
    const AllowAuth auth{localAllowRev, c.host.revision()};
    if (!t.metaAccepted) {
        if (t.metaMsg.empty()) {
            FileMetaMsg meta;
            meta.auth = auth;
            meta.fileId = t.id;
            meta.chunkCount = t.chunkCount;
            meta.fileSize = t.size;
            meta.name = t.name;
            // The directory length is always encoded; an empty target means
            // the host's default receive directory.
            meta.dir = t.remotePath;
            if (t.clipboardUpload)
                meta.flags = kFileMetaFlagClipboard;
            meta.hasHash = t.verify.hashSent && !t.clipboardUpload;
            if (meta.hasHash)
                meta.hash = t.hash;
            std::vector<uint8_t> m(1 + kFileMetaHeaderSize + t.name.size() + kFileMetaTailSize + meta.dir.size() +
                                   (meta.hasHash ? kFileHashSize : 0));
            const size_t n = buildFileMeta(m, meta);
            if (!n) {
                failTransfer(t, "cannot build the file meta", kFileFailOpen);
                return;
            }
            t.metaMsg.assign(m.begin(), m.begin() + static_cast<long>(n));
        }
        if (!t.metaQueued && c.ch.rtx.queue(t.metaMsg)) {
            t.metaQueued = true;
            t.lastProgressUs = now;
        }
        return;
    }
    // The host answers an accepted meta with FileResume. If that message is
    // lost or delayed, start from zero after a short grace period and resend
    // everything; duplicate chunks are accepted by the host. A late FileResume
    // after the fallback has started is ignored.
    if (!t.resumeReceived && t.chunkCount > 0 && now >= t.resumeDeadlineUs) {
        t.startWithoutResume();
        t.lastProgressUs = now;
    }
    if (!t.resumeReceived)
        return;
    // At most two chunks of one upload are in flight: the reliable window
    // stays available for input, clipboard and the other transfers.
    while (t.chunkQueued.size() < kUploadInFlight && c.ch.rtx.inFlight() < kFileInFlightBudget) {
        const bool retry = !t.retryChunks.empty();
        uint32_t idx = 0;
        if (retry) {
            idx = t.retryChunks.front();
            t.retryChunks.pop_front();
        } else if (t.chunkPos < t.chunkOrder.size()) {
            idx = t.chunkOrder[t.chunkPos++];
        } else {
            break;
        }
        if (t.isWritten(idx))
            continue;
        const size_t len = t.chunkLen(idx);
        chunkBuf_.resize(len);
        t.in.seekg(static_cast<std::streamoff>(static_cast<uint64_t>(idx) * kFileChunkSize));
        t.in.read(reinterpret_cast<char*>(chunkBuf_.data()), static_cast<std::streamsize>(len));
        if (static_cast<size_t>(t.in.gcount()) != len) {
            failTransfer(t, "source shrank", kFileFailOpen);
            return;
        }
        FileChunkMsg chunk;
        chunk.auth = auth;
        chunk.fileId = t.id;
        chunk.chunkIndex = idx;
        chunk.data = {chunkBuf_.data(), chunkBuf_.size()};
        std::vector<uint8_t> m(1 + kFileChunkHeaderSize + len);
        const size_t n = buildFileChunk(m, chunk);
        const auto id = n ? c.ch.rtx.queue(std::span<const uint8_t>(m.data(), n)) : std::nullopt;
        if (!id) {
            if (retry)
                t.retryChunks.push_front(idx);
            else
                --t.chunkPos;
            break;  // window full or build failure: retry next tick
        }
        t.chunkQueued[*id] = idx;
    }
}

void StreamClient::NetSession::pumpDownload(Candidate& c, Transfer& t, uint64_t now) {
    if (t.paused || t.getSent)
        return;
    if (t.clipboardGet) {
        ClipFileGetMsg get;
        get.auth = {localAllowRev, c.host.revision()};
        get.transferId = t.id;
        get.clock = t.clipClock;
        get.index = t.clipIndex;
        uint8_t buf[1 + kClipFileRequestBodySize];
        const size_t n = buildClipFileGet(buf, get);
        if (!n) {
            failTransfer(t, "cannot build the clipboard file request", kFileFailOpen);
            return;
        }
        if (c.ch.rtx.queue({buf, n})) {
            t.getSent = true;
            t.lastProgressUs = now;
        }
        return;
    }
    FileGetMsg get;
    get.auth = {localAllowRev, c.host.revision()};
    get.transferId = t.id;
    get.startChunk = t.contiguous;  // the local file keeps what it already has
    get.path = t.remotePath;
    std::vector<uint8_t> m(1 + kFileGetHeaderSize + get.path.size());
    const size_t n = buildFileGet(m, get);
    if (!n) {
        failTransfer(t, "cannot build the file request", kFileFailOpen);
        return;
    }
    if (c.ch.rtx.queue(std::span<const uint8_t>(m.data(), n))) {
        t.getSent = true;
        t.lastProgressUs = now;
    }
}

void StreamClient::NetSession::pumpTransfers(uint64_t now) {
    collectTransferCommands(now);
    collectNewTransfers(now);
    if (!active || !active->ch.encrypted || active->quiet) {
        // Without a session (or while the session is handed over to another
        // path) every transfer waits: the local files stay open and the
        // queue order is kept.
        publishUploadProgress();
        return;
    }
    Candidate& c = *active;
    const uint32_t perms = client.effectiveAllow_.load();

    // Acknowledgements of written chunks go out first: the host repeats a
    // chunk until it is acknowledged.
    flushFileAcks();

    // A transfer that stops making progress is failed instead of holding a
    // slot forever. A queued transfer waits for its slot without a deadline:
    // it has not started talking to the host yet.
    for (auto& up : transfers_) {
        Transfer& t = *up;
        if (!t.activeSlot || t.finished || t.paused)
            continue;
        // Managed hosts share one file budget across directions and sessions.
        // The smallest nonzero RFP1 rate is 1 kbps. Allow one full chunk per
        // local transfer in both directions at that rate, plus the normal
        // progress grace. This is a fixed upper bound, never extended by
        // Pings/ACKs. Independent path heartbeat deadlines still detect a
        // disconnected peer within seconds, even during this rate wait.
        constexpr uint64_t managedRateWaitUs =
            uint64_t(kFileChunkSize) * 8000 * StreamClient::kMaxParallelTransfers * 2;
        constexpr uint64_t verifyWaitUs = 5ull * 60 * 1000 * 1000;
        const uint64_t timeout =
            kFileProgressTimeoutUs + (managed() ? managedRateWaitUs : 0) + (t.verify.awaiting ? verifyWaitUs : 0);
        if (now - t.lastProgressUs > timeout)
            failTransfer(t, "no progress", kFileFailTimeout);
    }

    pumpClipboardFileGets(c, now);
    promoteTransfers(c, now, perms);

    // Round-robin over the active transfers: each of them gets a turn, so
    // one large transfer cannot starve the others.
    const size_t count = transfers_.size();
    for (size_t i = 0; i < count; ++i) {
        const size_t idx = (transferCursor_ + i) % count;
        Transfer& t = *transfers_[idx];
        if (!t.activeSlot || t.paused || t.finished)
            continue;
        if (t.download)
            pumpDownload(c, t, now);
        else
            pumpUpload(c, t, now);
    }
    if (count)
        transferCursor_ = (transferCursor_ + 1) % count;

    sweepFinishedTransfers();
    publishUploadProgress();
}

void StreamClient::NetSession::publishUploadProgress() {
    // The legacy atomics mirror the first active upload. With no active
    // upload they keep the values of the most recent one, so the UI still
    // shows the last file after it finished.
    for (const auto& up : transfers_) {
        const Transfer& t = *up;
        if (t.download || t.clipboardUpload || !t.activeSlot || t.finished)
            continue;
        client.fileBytesDone.store(std::min<uint64_t>(t.done, t.size));
        client.fileBytesTotal.store(t.size);
        std::lock_guard lk(client.fileMutex_);
        client.fileActiveName_ = t.name;
        break;
    }
    size_t queued = 0;
    {
        std::lock_guard lk(client.fileMutex_);
        queued += client.fileQueue_.size();
    }
    for (const auto& up : transfers_) {
        const Transfer& t = *up;
        if (!t.download && !t.clipboardUpload && !t.activeSlot && !t.finished)
            ++queued;
    }
    client.fileQueueCount.store(static_cast<uint32_t>(queued));
}

void StreamClient::NetSession::sendFileCtl(Candidate& c, uint32_t id, FileCtlAction action) {
    FileCtlMsg ctl;
    ctl.auth = {localAllowRev, c.host.revision()};
    ctl.transferId = id;
    ctl.action = static_cast<uint8_t>(action);
    uint8_t m[32];
    const size_t n = buildFileCtl(m, ctl);
    if (n)
        c.ch.rtx.queue({m, n});
}

void StreamClient::NetSession::queueFileAck(uint32_t transferId, uint32_t chunkIndex, uint8_t status) {
    pendingAcks_.push_back({transferId, chunkIndex, status});
    // The host repeats a chunk until it is acknowledged, so a bounded queue
    // is enough: the oldest one is dropped rather than growing forever.
    while (pendingAcks_.size() > 64)
        pendingAcks_.pop_front();
    flushFileAcks();
}

void StreamClient::NetSession::flushFileAcks() {
    if (!active || !active->ch.encrypted)
        return;
    while (!pendingAcks_.empty()) {
        const FileAckPending ack = pendingAcks_.front();
        uint8_t m[16];
        const size_t n = buildFileAck(m, ack.transferId, ack.chunkIndex, ack.status);
        if (!n || !active->ch.rtx.queue({m, n}))
            break;  // the window is full: the acknowledgement goes out later
        pendingAcks_.pop_front();
    }
}

void StreamClient::NetSession::onReliableAck(uint32_t messageId, uint64_t now) {
    for (auto& up : transfers_) {
        Transfer& t = *up;
        if (t.download)
            continue;
        if (t.chunkQueued.count(messageId) != 0) {
            t.onChunkAcked(messageId, now);
            return;
        }
    }
}

void StreamClient::NetSession::handleFileVerifyResult(std::vector<uint8_t>& msg) {
    FileVerifyResultMsg result;
    if (!parseFileVerifyResult(msg, result))
        return;
    Transfer* t = findTransfer(result.fileId);
    if (!t || t->download || t->finished)
        return;
    const auto action = t->verify.onResult(result.status);
    if (action == UploadVerifyState::Action::Finish) {
        t->lastProgressUs = nowUs();
        finishTransfer(*t);
    } else if (action == UploadVerifyState::Action::Fail) {
        failTransfer(*t,
                     result.status == static_cast<uint8_t>(FileVerifyStatus::Mismatch)
                         ? "host reported a hash mismatch"
                         : "host could not verify the file",
                     kFileFailWrite);
    } else {
        // The result arrived before all chunk FileResults (or before the
        // meta was accepted). Keep it until progress completes; do not fail
        // the upload's progress timeout while this verified state waits.
        t->lastProgressUs = nowUs();
    }
}

void StreamClient::NetSession::handleClipFilePull(Candidate& c, std::vector<uint8_t>& msg) {
    ClipFilePullMsg req;
    if (!parseClipFilePull(msg, req))
        return;
    const bool permitted = (client.effectiveAllow_.load() & kCapClipToHost) &&
                           (myCaps & c.host.snapshot().caps & kCapClipFiles) && publishedClipFilesValid &&
                           req.clock == publishedClipFilesClock && req.index < publishedClipPaths.size() &&
                           req.index < publishedClipFiles.size() && !publishedClipFiles[req.index].isDirectory();
    switch (classifyClipAuth(req.auth, c.host.revision(), localAllowRev, permitted)) {
    case ClipAuthVerdict::Future: stageApp(c, msg); return;
    case ClipAuthVerdict::Apply: break;
    default: return;  // stale or denied: the host times the pull out
    }
    if ((req.transferId & 0x80000000u) == 0 || findTransfer(req.transferId))
        return;
    const ClipFileDesc& desc = publishedClipFiles[req.index];
    const std::string& path = publishedClipPaths[req.index];
    std::error_code ec;
    if (path.empty() || !std::filesystem::is_regular_file(pathFromUtf8(path), ec) || ec ||
        std::filesystem::file_size(pathFromUtf8(path), ec) != desc.size || ec)
        return;
    auto t = std::make_unique<Transfer>();
    t->id = req.transferId;
    t->download = false;
    t->clipboardUpload = true;
    t->clipIndex = req.index;
    t->clipClock = req.clock;
    t->clipExpectedSize = desc.size;
    t->localPath = path;
    t->name = desc.name;
    if (const size_t slash = t->name.find_last_of('/'); slash != std::string::npos)
        t->name = t->name.substr(slash + 1);
    if (t->name.size() > kFileMetaMaxName)
        t->name.resize(kFileMetaMaxName);
    t->lastProgressUs = nowUs();
    transfers_.push_back(std::move(t));
}

void StreamClient::NetSession::pumpClipboardFileGets(Candidate& c, uint64_t now) {
    (void)c;
    std::shared_ptr<ClipFileBridge> bridge;
    {
        std::lock_guard lk(client.clipFilesMutex_);
        bridge = client.activeClipFileBridge_;
    }
    for (auto& up : transfers_) {
        Transfer& t = *up;
        if (!t.clipboardGet || t.finished || t.cancelled)
            continue;
        if (!bridge || t.clipBridge != bridge || !bridge->authorized()) {
            failTransfer(t, "clipboard file revoked", kFileFailRejected);
        }
    }
    if (!bridge || !bridge->authorized())
        return;
    size_t activeCount = 0;
    for (const auto& up : transfers_) {
        if (up->clipboardGet && up->clipBridge == bridge && !up->finished)
            ++activeCount;
    }
    while (activeCount < 2) {
        uint32_t index = 0;
        if (!bridge->nextPending(index))
            break;
        if (index >= bridge->descriptors().size() || bridge->descriptors()[index].isDirectory()) {
            bridge->fail(index);
            continue;
        }
        const uint32_t id = client.allocTransferId();
        if (id == 0 || findTransfer(id)) {
            bridge->fail(index);
            continue;
        }
        const ClipFileDesc& desc = bridge->descriptors()[index];
        std::string base = desc.name;
        if (const size_t slash = base.find_last_of('/'); slash != std::string::npos)
            base = base.substr(slash + 1);
        if (base.size() > kFileMetaMaxName)
            base.resize(kFileMetaMaxName);
        auto t = std::make_unique<Transfer>();
        t->id = id;
        t->download = true;
        t->clipboardGet = true;
        t->clipIndex = index;
        t->clipClock = bridge->clock();
        t->clipBridge = bridge;
        t->clipExpectedSize = desc.size;
        t->name = std::move(base);
        std::error_code ec;
        const auto stagingDir = std::filesystem::temp_directory_path(ec) / "remoteflash-clipboard-client";
        if (ec) {
            bridge->fail(index);
            continue;
        }
        t->localPath = pathToUtf8(stagingDir / (std::to_string(t->clipClock) + "-" + std::to_string(index) + "-" +
                                                std::to_string(id) + ".bin"));
        t->lastProgressUs = now;
        bridge->markActive(index, id);
        transfers_.push_back(std::move(t));
        ++activeCount;
    }
}

// ---------------------------------------------------------------------------
// Downloads
// ---------------------------------------------------------------------------

bool StreamClient::NetSession::markDownloadChunk(Transfer& t, uint32_t idx, size_t len) {
    if (idx / 64 >= t.received.size())
        return false;
    if (t.received[idx / 64] & Transfer::bit(idx))
        return false;  // already on disk
    t.received[idx / 64] |= Transfer::bit(idx);
    ++t.receivedCount;
    t.done += len;
    if (t.size && t.done > t.size)
        t.done = t.size;
    // The contiguous prefix is what a reconnect resumes from.
    while (t.contiguous / 64 < t.received.size() && (t.received[t.contiguous / 64] & Transfer::bit(t.contiguous)))
        ++t.contiguous;
    client.setTransferProgress(t.id, t.done, t.size);
    return true;
}

void StreamClient::NetSession::handleFileGetMeta(std::vector<uint8_t>& msg) {
    FileGetMetaMsg meta;
    if (!parseFileGetMeta(msg, meta))
        return;
    Transfer* t = findTransfer(meta.transferId);
    if (!t || !t->download || t->finished)
        return;
    if (meta.status != static_cast<uint8_t>(FileGetStatus::Ok)) {
        // The host refused the file or could not read it.
        int fail = kFileFailRejected;
        if (meta.status == static_cast<uint8_t>(FileGetStatus::NotFound) ||
            meta.status == static_cast<uint8_t>(FileGetStatus::NotAFile))
            fail = kFileFailOpen;
        else if (meta.status == static_cast<uint8_t>(FileGetStatus::Failed))
            fail = kFileFailWrite;
        failTransfer(*t, "the host did not serve the file", fail);
        return;
    }
    t->fileSize = meta.fileSize;
    t->size = meta.fileSize;
    t->chunkCount = meta.chunkCount;
    if (!meta.name.empty())
        t->name = meta.name;
    t->metaReceived = true;
    // A reconnect repeats the meta: the prefix already on disk must survive.
    if (t->received.size() != Transfer::words(t->chunkCount)) {
        t->received.assign(Transfer::words(t->chunkCount), 0);
        t->receivedCount = 0;
        t->contiguous = 0;
    }
    t->lastProgressUs = nowUs();
    client.setTransferProgress(t->id, t->done, t->size);
    if (t->chunkCount == 0)
        finishTransfer(*t);  // an empty file is complete right away
}

void StreamClient::NetSession::handleFileData(std::vector<uint8_t>& msg) {
    FileDataMsg data;
    if (!parseFileData(msg, data))
        return;
    Transfer* t = findTransfer(data.transferId);
    // Data of an unknown or finished transfer has no home: ignore it.
    if (!t || !t->download || t->finished || !t->localOpen)
        return;
    if (t->chunkCount && data.chunkIndex >= t->chunkCount)
        return;  // a chunk beyond the announced file: it does not belong here
    const uint64_t offset = static_cast<uint64_t>(data.chunkIndex) * kFileChunkSize;
    // A short or long chunk would leave a hole that the chunk count alone
    // cannot reveal, so the transfer fails instead of reporting a complete
    // file with missing bytes.
    const auto abortChunk = [&](const char* why, int fail) {
        queueFileAck(t->id, data.chunkIndex, 1);
        if (active)
            sendFileCtl(*active, t->id, FileCtlAction::Cancel);
        failTransfer(*t, why, fail);
    };
    if (t->size && data.data.size() != std::min<uint64_t>(kFileChunkSize, t->size - offset)) {
        remoteflash::log::warn("file transfer: download %u chunk %u has %zu bytes\n", t->id, data.chunkIndex,
                               data.data.size());
        return abortChunk("the host sent a chunk of the wrong size", kFileFailWrite);
    }
    // Chunks may arrive out of order: each one is written at its own offset.
    t->out.seekp(static_cast<std::streamoff>(offset));
    t->out.write(reinterpret_cast<const char*>(data.data.data()), static_cast<std::streamsize>(data.data.size()));
    if (!t->out.good())
        // The local file cannot hold the data: tell the host to stop and drop
        // the partial file.
        return abortChunk("cannot write the local file", kFileFailLocalWrite);
    queueFileAck(t->id, data.chunkIndex, 0);
    if (!markDownloadChunk(*t, data.chunkIndex, data.data.size()))
        return;  // a duplicate chunk: it is on disk already
    t->lastProgressUs = nowUs();
    if (t->chunkCount && t->receivedCount == t->chunkCount)
        finishTransfer(*t);
}

// ---------------------------------------------------------------------------
// Directory listings
// ---------------------------------------------------------------------------

void StreamClient::NetSession::publishDirListing(uint8_t status) {
    if (!dirRequest_)
        return;
    StreamClient::DirListing out;
    out.requestId = dirRequest_->requestId;
    out.status = status;
    out.path = dirRequest_->path;
    out.entries = std::move(dirRequest_->entries);
    dirRequest_.reset();
    std::lock_guard lk(client.fileBrowserMutex_);
    client.dirResults_.push_back(std::move(out));
    while (client.dirResults_.size() > 2)
        client.dirResults_.pop_front();
}

void StreamClient::NetSession::handleDirListResult(std::vector<uint8_t>& msg) {
    DirListResultMsg res;
    if (!parseDirListResult(msg, res))
        return;
    if (!dirRequest_ || dirRequest_->requestId != res.requestId)
        return;  // a page of a listing that was superseded
    dirRequest_->status = res.status;
    if (!res.path.empty())
        dirRequest_->path = res.path;
    for (const auto& e : res.entries) {
        StreamClient::RemoteEntry entry;
        entry.name = e.name;
        entry.type = e.type;
        entry.size = e.size;
        entry.mtimeSec = e.mtimeSec;
        dirRequest_->entries.push_back(std::move(entry));
    }
    if (res.last || res.status != static_cast<uint8_t>(DirStatus::Ok))
        publishDirListing(res.status);
}

void StreamClient::NetSession::pumpDirList(Candidate& c, uint64_t now) {
    // A newer request supersedes the unfinished one.
    std::deque<StreamClient::DirRequest> reqs;
    {
        std::lock_guard lk(client.fileBrowserMutex_);
        reqs.swap(client.dirRequests_);
    }
    for (auto& r : reqs) {
        DirAccum acc;
        acc.requestId = r.requestId;
        acc.path = std::move(r.path);
        acc.startedUs = now;
        dirRequest_ = std::move(acc);
    }
    if (!dirRequest_)
        return;
    if (!dirRequest_->sent) {
        if ((client.effectiveAllow_.load() & kCapFileBrowse) == 0) {
            // The host will never answer a listing it may not serve: answer
            // locally instead of leaving the UI waiting.
            publishDirListing(static_cast<uint8_t>(DirStatus::Denied));
            return;
        }
        DirListMsg list;
        list.auth = {localAllowRev, c.host.revision()};
        list.requestId = dirRequest_->requestId;
        list.path = dirRequest_->path;
        std::vector<uint8_t> m(1 + kDirListHeaderSize + list.path.size());
        const size_t n = buildDirList(m, list);
        if (!n) {
            publishDirListing(static_cast<uint8_t>(DirStatus::Failed));
            return;
        }
        if (c.ch.rtx.queue(std::span<const uint8_t>(m.data(), n))) {
            dirRequest_->sent = true;
            dirRequest_->startedUs = now;
        }
        return;
    }
    // The host did not answer in time.
    if (now - dirRequest_->startedUs > kFileProgressTimeoutUs)
        publishDirListing(static_cast<uint8_t>(DirStatus::Failed));
}

// ---------------------------------------------------------------------------
// Host-side file operations
// ---------------------------------------------------------------------------

void StreamClient::NetSession::publishFileOpResult(uint32_t requestId, FileOpStatus status) {
    std::lock_guard lk(client.fileBrowserMutex_);
    client.fileOpResults_.push_back({requestId, static_cast<uint8_t>(status)});
    while (client.fileOpResults_.size() > 16)
        client.fileOpResults_.pop_front();
}

void StreamClient::NetSession::handleFileOpResult(std::vector<uint8_t>& msg) {
    FileOpResultMsg res;
    if (!parseFileOpResult(msg, res))
        return;
    pendingOps_.erase(res.requestId);
    publishFileOpResult(res.requestId, static_cast<FileOpStatus>(res.status));
}

void StreamClient::NetSession::pumpFileOps(Candidate& c, uint64_t now) {
    std::deque<StreamClient::FileOpRequest> reqs;
    {
        std::lock_guard lk(client.fileBrowserMutex_);
        reqs.swap(client.fileOpRequests_);
    }
    for (size_t i = 0; i < reqs.size(); ++i) {
        const StreamClient::FileOpRequest& r = reqs[i];
        if ((client.effectiveAllow_.load() & kCapFileModify) == 0) {
            // The host would refuse the operation: answer locally.
            publishFileOpResult(r.requestId, FileOpStatus::Denied);
            continue;
        }
        FileOpMsg op;
        op.auth = {localAllowRev, c.host.revision()};
        op.requestId = r.requestId;
        op.op = r.op;
        op.path = r.path;
        op.arg = r.arg;
        std::vector<uint8_t> m(1 + kFileOpHeaderSize + op.path.size() + op.arg.size());
        const size_t n = buildFileOp(m, op);
        if (!n) {
            publishFileOpResult(r.requestId, FileOpStatus::Failed);
            continue;
        }
        if (!c.ch.rtx.queue(std::span<const uint8_t>(m.data(), n))) {
            // The reliable window is full: the whole batch goes back and is
            // retried on the next tick.
            std::lock_guard lk(client.fileBrowserMutex_);
            for (size_t k = reqs.size(); k > i; --k)
                client.fileOpRequests_.push_front(reqs[k - 1]);
            break;
        }
        pendingOps_[r.requestId] = now;
    }
    // An operation the host never answered is failed instead of waiting
    // forever.
    for (auto it = pendingOps_.begin(); it != pendingOps_.end();) {
        if (now - it->second > kFileProgressTimeoutUs) {
            const uint32_t id = it->first;
            it = pendingOps_.erase(it);
            publishFileOpResult(id, FileOpStatus::Failed);
        } else {
            ++it;
        }
    }
}

}  // namespace remoteflash
