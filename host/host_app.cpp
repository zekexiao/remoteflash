// Reliable application messages on top of the control channel: session
// negotiation, authorization updates, session config, clipboard versions and
// file uploads. These run only once a message is complete and ordered.

#include <algorithm>
#include <cstring>

#include "clipboard_sync.h"
#include "file_access.h"
#include "file_receiver.h"
#include "host_network_impl.h"
#include "common/state_dir.h"
#include "media/media_backend.h"
#include "monitor_list.h"
#ifdef _WIN32
#include "utf8_conv.h"
#endif
#include "remoteflash/log.h"
#include "remoteflash/relay_auth.h"
#include "remoteflash/session_state.h"
#include "shared_state.h"

SessionFileTransport::SessionFileTransport(HostSession& s, const ResourcePolicy& policy, FileBudget& usage,
                                           HostNetwork& network)
    : session(s), policy(policy), usage(usage), network(network) {}

bool SessionFileTransport::allowDownload(uint64_t size) {
    return size <= policy.limits[ResourcePolicy::FileBytes] && usage.permits(policy, session.batchBytes, size);
}

bool SessionFileTransport::readyForData(size_t bytes) {
    return !session.grant ||
           (usage.ready(session.route, false, nowUs()) && usage.permits(policy, session.batchBytes, bytes));
}

bool SessionFileTransport::queueMessage(std::span<const uint8_t> msg) {
    if (session.activePath->ch.rtx.inFlight() >= 8)
        return false;
    if (session.grant && msg.front() == static_cast<uint8_t>(ReliableApp::FileData)) {
        const auto bytes = msg.size() - 1 - kFileDataHeaderSize;
        session.activityUs = nowUs();
        if (!usage.charge(policy, session.route, false, bytes, session.activityUs, policy.serial))
            return false;
        session.batchBytes += bytes;
    }
    if (!session.activePath->ch.rtx.queue(msg).has_value())
        return false;
    const auto tag = static_cast<ReliableApp>(msg.front());
    if (tag == ReliableApp::FileGetMeta || tag == ReliableApp::FileData)
        network.onFileBufferQueued(session.id, msg);
    return true;
}

size_t SessionFileTransport::inFlight() const {
    return session.activePath->ch.rtx.inFlight();
}

namespace {
constexpr uint64_t kFileAdmissionRetryUs = 300'000;
constexpr uint64_t kFileAdmissionTimeoutUs = 5'000'000;
constexpr uint32_t kClipPullIdHighBit = 0x80000000u;

std::filesystem::path clipboardStagingDir() {
    std::string base = remoteflash::state::file("clipboard-stage");
    if (base.empty()) {
        std::error_code ec;
        return std::filesystem::temp_directory_path(ec) / "remoteflash-clipboard";
    }
    return nativePath(base);
}

std::string baseNameOf(const std::string& relative) {
    const size_t slash = relative.find_last_of('/');
    std::string name = slash == std::string::npos ? relative : relative.substr(slash + 1);
    if (name.size() > kFileMetaMaxName)
        name.resize(kFileMetaMaxName);
    return name;
}

FileMetaContract uploadContract(const FileUploadPlan& plan) {
    FileMetaContract contract;
    contract.direction = 0;
    contract.fileSize = plan.fileSize;
    contract.chunkCount = plan.chunkCount;
    contract.name = plan.name;
    contract.target = plan.targetDir;
    return contract;
}

FileMetaContract downloadContract(const FileGetInfo& info) {
    FileMetaContract contract;
    contract.direction = 1;
    contract.fileSize = info.fileSize;
    contract.chunkCount = info.chunkCount;
    contract.startChunk = info.startChunk;
    contract.name = info.name;
    contract.target = info.path;
    return contract;
}

bool matchesUploadContract(const IncomingFile& file, const FileMetaContract& contract) {
    return contract.direction == 0 && file.fileSize == contract.fileSize && file.chunkCount == contract.chunkCount &&
           file.displayName == contract.name && file.targetDir == contract.target;
}
}  // namespace

std::string HostNetwork::downloadBatchKey(uint64_t sessionId, uint32_t transferId) {
    return std::to_string(sessionId) + ":" + std::to_string(transferId);
}

void HostNetwork::adoptFileBatch(FileBatchState& batch, const FileAdmission& admission) {
    batch = {};
    batch.id = admission.id;
    batch.direction = admission.direction;
    batch.declared = admission.declared;
    batch.chunkCount = admission.chunkCount;
    batch.contract = admission.contract;
    batch.state = 0;
}

void HostNetwork::reportFileBatch(FileBatchState& batch, int phase, uint64_t bytes) {
    batch.state = phase;
    batch.bytes = std::min(bytes, batch.declared);
    relay.fileBatchReport(batch.id.data(), batch.direction, static_cast<uint8_t>(phase), batch.declared, batch.bytes);
}

void HostNetwork::progressUploadBatch(const FileKey& key, size_t bytes, bool complete) {
    if (!managed)
        return;
    auto it = uploadBatches.find(key);
    if (it == uploadBatches.end() || it->second.state >= 2)
        return;
    auto& batch = it->second;
    batch.bytes = std::min(batch.declared, batch.bytes + static_cast<uint64_t>(bytes));
    reportFileBatch(batch, complete ? 2 : 1, complete ? batch.declared : batch.bytes);
}

void HostNetwork::closeUploadBatch(const FileKey& key, int phase) {
    if (!managed)
        return;
    auto it = uploadBatches.find(key);
    if (it == uploadBatches.end())
        return;
    if (it->second.state < 2)
        reportFileBatch(it->second, phase, it->second.bytes);
    uploadBatches.erase(it);
}

void HostNetwork::closeUploadBatches(UploadOwner owner, int phase) {
    if (!managed)
        return;
    for (auto it = uploadBatches.begin(); it != uploadBatches.end();) {
        if (it->first.owner == owner) {
            if (it->second.state < 2)
                reportFileBatch(it->second, phase, it->second.bytes);
            it = uploadBatches.erase(it);
        } else {
            ++it;
        }
    }
}

void HostNetwork::onFileBufferQueued(uint64_t sessionId, std::span<const uint8_t> msg) {
    if (!managed || msg.empty())
        return;
    if (msg[0] == static_cast<uint8_t>(ReliableApp::FileGetMeta)) {
        FileGetMetaMsg meta;
        if (!parseFileGetMeta(msg, meta) || meta.status != static_cast<uint8_t>(FileGetStatus::Ok) ||
            meta.transferId == 0)
            return;
        const auto it = downloadBatches.find(downloadBatchKey(sessionId, meta.transferId));
        if (it == downloadBatches.end() || !it->second.preAdmitted)
            return;
        if (meta.chunkCount != it->second.contract.chunkCount || meta.fileSize != it->second.contract.fileSize ||
            meta.name != it->second.contract.name) {
            reportFileBatch(it->second, 4, it->second.bytes);
            downloadBatches.erase(it);
            return;
        }
        // The admission decision already reserved this transfer's batch. Do
        // not open a second batch when the accepted metadata reaches the wire.
        it->second.preAdmitted = false;
        if (it->second.chunkCount == 0) {
            reportFileBatch(it->second, 2, it->second.declared);
            downloadBatches.erase(it);
        }
    } else if (msg[0] == static_cast<uint8_t>(ReliableApp::FileData)) {
        FileDataMsg data;
        if (!parseFileData(msg, data))
            return;
        const auto it = downloadBatches.find(downloadBatchKey(sessionId, data.transferId));
        if (it == downloadBatches.end() || it->second.state >= 2)
            return;
        auto& batch = it->second;
        if (!batch.seen.insert(data.chunkIndex).second)
            return;
        batch.bytes = std::min(batch.declared, batch.bytes + data.data.size());
        reportFileBatch(batch, 1, batch.bytes);
    }
}

void HostNetwork::onDownloadAck(uint64_t sessionId, uint32_t transferId, uint32_t chunkIndex, uint8_t status) {
    if (!managed)
        return;
    const std::string key = downloadBatchKey(sessionId, transferId);
    auto it = downloadBatches.find(key);
    if (it == downloadBatches.end() || it->second.state >= 2)
        return;
    auto& batch = it->second;
    if (status != 0) {
        reportFileBatch(batch, 4, batch.bytes);
        downloadBatches.erase(it);
        return;
    }
    batch.acked.insert(chunkIndex);
    if (batch.chunkCount > 0 && batch.acked.size() >= batch.chunkCount) {
        reportFileBatch(batch, 2, batch.declared);
        downloadBatches.erase(it);
    }
}

void HostNetwork::closeDownloadBatch(uint64_t sessionId, uint32_t transferId, int phase) {
    if (!managed)
        return;
    auto it = downloadBatches.find(downloadBatchKey(sessionId, transferId));
    if (it == downloadBatches.end())
        return;
    if (it->second.state < 2)
        reportFileBatch(it->second, phase, it->second.bytes);
    downloadBatches.erase(it);
}

void HostNetwork::closeDownloadBatches(uint64_t sessionId, int phase) {
    if (!managed)
        return;
    const std::string prefix = std::to_string(sessionId) + ":";
    for (auto it = downloadBatches.begin(); it != downloadBatches.end();) {
        if (it->first.rfind(prefix, 0) == 0) {
            if (it->second.state < 2)
                reportFileBatch(it->second, phase, it->second.bytes);
            it = downloadBatches.erase(it);
        } else {
            ++it;
        }
    }
}

void HostNetwork::requestFileAdmission(HostSession& s, uint8_t direction, uint32_t transferId, UploadOwner owner,
                                       uint64_t declared, uint32_t chunkCount, std::vector<uint8_t> request,
                                       FileMetaContract contract) {
    if (!managed)
        return;
    FileAdmission admission;
    randombytes_buf(admission.id.data(), admission.id.size());
    admission.direction = direction;
    admission.declared = declared;
    admission.chunkCount = chunkCount;
    admission.sessionId = s.id;
    admission.owner = owner;
    admission.transferId = transferId;
    admission.contract = std::move(contract);
    admission.request = std::move(request);
    const uint64_t now = nowUs();
    admission.deadlineUs = now + kFileAdmissionTimeoutUs;
    admission.nextRetryUs = now + kFileAdmissionRetryUs;
    relay.fileBatchReport(admission.id.data(), admission.direction, 0, admission.declared, 0);
    fileAdmissions.emplace(admission.id, std::move(admission));
}

HostNetwork::FileAdmission* HostNetwork::findFileAdmission(uint8_t direction, uint64_t sessionId, UploadOwner owner,
                                                           uint32_t transferId) {
    for (auto& [id, admission] : fileAdmissions) {
        if (admission.direction != direction || admission.sessionId != sessionId || admission.transferId != transferId)
            continue;
        if (direction == 0 && !(admission.owner == owner))
            continue;
        return &admission;
    }
    return nullptr;
}

bool HostNetwork::cancelFileAdmission(uint8_t direction, uint64_t sessionId, UploadOwner owner, uint32_t transferId) {
    FileAdmission* found = findFileAdmission(direction, sessionId, owner, transferId);
    if (!found)
        return false;
    const FileAdmission admission = *found;
    fileAdmissions.erase(admission.id);
    relay.fileBatchReport(admission.id.data(), admission.direction, 3, admission.declared, 0);
    remoteflash::log::info("file batch admission cancelled before decision (direction %u, transfer %u)\n",
                           admission.direction, admission.transferId);
    return true;
}

void HostNetwork::cancelFileAdmissions(uint64_t sessionId, uint8_t direction, std::optional<UploadOwner> owner) {
    for (auto it = fileAdmissions.begin(); it != fileAdmissions.end();) {
        const FileAdmission& admission = it->second;
        if (admission.sessionId == sessionId && admission.direction == direction &&
            (!owner || admission.owner == *owner)) {
            const FileAdmission closed = admission;
            it = fileAdmissions.erase(it);
            relay.fileBatchReport(closed.id.data(), closed.direction, 3, closed.declared, 0);
        } else {
            ++it;
        }
    }
}

void HostNetwork::reportAdmissionClosed(const FileAdmission& admission, int state) {
    relay.fileBatchReport(admission.id.data(), admission.direction, static_cast<uint8_t>(state), admission.declared, 0);
}

void HostNetwork::sendUploadFeedback(HostSession& s, uint32_t fileId, FileStatus status) {
    if (!s.activePath)
        return;
    uint8_t out[32];
    const size_t n = buildFileResult(out, fileId, kFileResultMetaPart, status);
    if (n && !s.activePath->ch.rtx.queue({out, n}))
        remoteflash::log::warn("file transfer: cannot queue upload refusal for %u\n", fileId);
}

void HostNetwork::sendDownloadFeedback(HostSession& s, uint32_t transferId) {
    if (!s.activePath)
        return;
    SessionFileTransport tx(s, policy, fileBudget, *this);
    browser.denyFileGet(s.id, transferId, tx);
}

void HostNetwork::rejectFileAdmission(const FileAdmission& admission, uint8_t reason, bool timeout) {
    remoteflash::log::warn("file batch admission rejected (direction %u, transfer %u, reason %u%s)\n",
                           admission.direction, admission.transferId, reason, timeout ? ", timeout" : "");
    if (HostSession* s = sessionById(admission.sessionId); s && s->activePath) {
        if (admission.direction == 0)
            sendUploadFeedback(*s, admission.transferId, timeout ? FileStatus::Failed : FileStatus::Rejected);
        else
            sendDownloadFeedback(*s, admission.transferId);
    }
}

void HostNetwork::pumpFileAdmissions(uint64_t now) {
    for (auto it = fileAdmissions.begin(); it != fileAdmissions.end();) {
        if (now >= it->second.deadlineUs) {
            const FileAdmission admission = it->second;
            it = fileAdmissions.erase(it);
            // The open report may have reached the master even though every
            // reply was lost; release a possible reservation.
            relay.fileBatchReport(admission.id.data(), admission.direction, 3, admission.declared, 0);
            rejectFileAdmission(admission, static_cast<uint8_t>(relay::FileBatchReason::Unavailable), true);
        } else {
            if (now >= it->second.nextRetryUs) {
                it->second.nextRetryUs = now + kFileAdmissionRetryUs;
                relay.fileBatchReport(it->second.id.data(), it->second.direction, 0, it->second.declared, 0);
            }
            ++it;
        }
    }
}

void HostNetwork::fileBatchReply(std::span<const uint8_t> record) {
    if (!managed || record.size() != relay::kFileBatchReplySize)
        return;
    relay::FileBatchReplyView reply;
    if (!relay::readFileBatchReply(record.data(), record.size(), reply))
        return;
    if (hostDeviceId.size() != relay::kIdSize || std::memcmp(reply.device, hostDeviceId.data(), relay::kIdSize) != 0 ||
        std::memcmp(reply.device, managed->device.data(), relay::kIdSize) != 0)
        return;
    if (!identityVerify(record.data() + relay::kFileBatchReplySignedSize,
                        record.first(relay::kFileBatchReplySignedSize), managed->issuerKey.data()))
        return;
    if (!relay::authTimestampFresh(reply.issued) || !relay::authTimestampFresh(reply.reportTimestamp))
        return;
    const uint64_t clockSkew = reply.issued > reply.reportTimestamp ? reply.issued - reply.reportTimestamp
                                                                    : reply.reportTimestamp - reply.issued;
    if (clockSkew > 300)
        return;
    std::array<uint8_t, 16> batchKey{};
    std::memcpy(batchKey.data(), reply.batchId, batchKey.size());
    const auto found = fileAdmissions.find(batchKey);
    if (found == fileAdmissions.end())
        return;  // duplicate, replayed after resolution, or cancelled
    const FileAdmission admission = found->second;
    if (admission.direction != reply.direction || admission.declared != reply.declared)
        return;  // a trusted but mismatched answer cannot admit this transfer
    fileAdmissions.erase(found);
    if (reply.decision == static_cast<uint8_t>(relay::FileBatchDecision::Accepted))
        commitFileAdmission(admission);
    else
        rejectFileAdmission(admission, reply.reason, false);
}

void HostNetwork::commitFileAdmission(const FileAdmission& admission) {
    HostSession* s = sessionById(admission.sessionId);
    if (!s || !s->activePath || s->activePath->drop) {
        reportAdmissionClosed(admission, 3);
        return;
    }
    if (admission.direction == 0) {
        if (!(effective(*s) & kCapFileUpload) || !(uploadOwner(s->nonce, s->id) == admission.owner)) {
            sendUploadFeedback(*s, admission.transferId, FileStatus::Rejected);
            reportAdmissionClosed(admission, 4);
            return;
        }
        const FileUploadPlan plan = inspectFileMeta(files, admission.owner, admission.request);
        if (!plan.ok || plan.declared != admission.declared || plan.chunkCount != admission.chunkCount ||
            plan.fileSize != admission.contract.fileSize || uploadContract(plan) != admission.contract ||
            plan.fileSize > policy.limits[ResourcePolicy::FileBytes]) {
            sendUploadFeedback(*s, admission.transferId, FileStatus::Rejected);
            reportAdmissionClosed(admission, 4);
            return;
        }
        const FileKey key{admission.owner, admission.transferId};
        if (const auto existing = files.find(key);
            existing != files.end() && !matchesUploadContract(existing->second, admission.contract)) {
            sendUploadFeedback(*s, admission.transferId, FileStatus::Rejected);
            reportAdmissionClosed(admission, 4);
            return;
        }
        if (uploadBatches.find(key) != uploadBatches.end()) {
            sendUploadFeedback(*s, admission.transferId, FileStatus::Rejected);
            reportAdmissionClosed(admission, 4);
            return;
        }
        const FileOpResult result = handleFileMetaStrict(files, admission.owner, admission.request);
        if (result.status == FileStatus::Accepted)
            uploadStateDirty = true;
        if (result.status != FileStatus::Accepted) {
            sendUploadFeedback(*s, admission.transferId,
                               result.status == FileStatus::Failed ? FileStatus::Failed : FileStatus::Rejected);
            reportAdmissionClosed(admission, 4);
            return;
        }
        if (admission.declared == 0) {
            relay.fileBatchReport(admission.id.data(), 0, 2, 0, 0);
        } else {
            FileBatchState batch;
            adoptFileBatch(batch, admission);
            uploadBatches[key] = batch;
        }
        sendUploadFeedback(*s, result.fileId, FileStatus::Accepted);
        queueFileResume(*s, result.fileId);
        return;
    }
    if (!(effective(*s) & kCapFileBrowse) || !policy.has(ResourcePolicy::Download) ||
        !policy.limits[ResourcePolicy::DownloadKbps] || !policy.paths[s->route].file) {
        sendDownloadFeedback(*s, admission.transferId);
        reportAdmissionClosed(admission, 4);
        return;
    }
    FileGetMsg request;
    if (!parseFileGet(admission.request, request)) {
        sendDownloadFeedback(*s, admission.transferId);
        reportAdmissionClosed(admission, 4);
        return;
    }
    SessionFileTransport tx(*s, policy, fileBudget, *this);
    const FileGetInfo info = browser.inspectFileGet(request, tx);
    if (info.status != FileGetStatus::Ok || info.remainingBytes() != admission.declared ||
        info.remainingChunks() != admission.chunkCount || info.fileSize != admission.contract.fileSize ||
        downloadContract(info) != admission.contract) {
        sendDownloadFeedback(*s, admission.transferId);
        reportAdmissionClosed(admission, 4);
        return;
    }
    closeDownloadBatch(s->id, admission.transferId, 3);
    FileBatchState batch;
    adoptFileBatch(batch, admission);
    batch.preAdmitted = true;
    const std::string key = downloadBatchKey(s->id, admission.transferId);
    downloadBatches[key] = batch;
    const FileGetStatus status = browser.onFileGet(request, s->id, tx);
    if (status != FileGetStatus::Ok) {
        auto live = downloadBatches.find(key);
        if (live != downloadBatches.end() && live->second.id == admission.id)
            downloadBatches.erase(live);
        reportAdmissionClosed(admission, 4);
    }
}

bool HostNetwork::canManageMonitors(const HostSession& s) const {
    constexpr auto required = kCapKeyPhysical | kCapPointer;
    return s.activePath && s.activePath->isActive() && !s.activePath->drop && s.activePath->ch.encrypted &&
           (!managed || (s.grant && (s.grant->permissions & kGrantView))) && (effective(s) & required) == required;
}

#ifdef _WIN32
bool HostNetwork::canSwitchDisplay(const HostSession& s) const {
    return canManageMonitors(s);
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
        if (sessions.size() != 1 || d.revoked || d.request || d.recovering || state.monitor.owner ||
            (d.owner && d.owner != s.id))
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

namespace {
bool monitorIsCurrent(const media::MonitorInfo& info, const ClientState::CurrentMonitor& current) {
    if (!current.known)
        return false;
#ifdef _WIN32
    if (!current.monitorId.empty() && !info.monitorId.empty())
        return _wcsicmp(info.monitorId.c_str(), current.monitorId.c_str()) == 0;
#else
    if (!current.name.empty() && !info.name.empty())
        return info.name == current.name;
#endif
    return info.index == current.index;
}
}  // namespace

void HostNetwork::handleMonitorList(HostSession& s, MonitorListRequestMsg request) {
    if (!s.activePath)
        return;
    if (s.monitorListReplies.size() >= 16) {
        terminatePath(*s.activePath, "monitor list reply overflow");
        return;
    }
    if (!canManageMonitors(s)) {
        s.monitorListReplies.push_back({request.requestId, MonitorListStatus::Denied, {}});
        return;
    }
    const auto monitors = media::enumerateMonitors();
    ClientState::CurrentMonitor current;
    {
        std::lock_guard lk(state.m);
        current = state.currentMonitor;
    }
    const auto result = host::buildMonitorListResult(
        request.requestId, monitors, [&](const media::MonitorInfo& info) { return monitorIsCurrent(info, current); });
    s.monitorListReplies.push_back(result);
}

void HostNetwork::handleMonitorSwitch(HostSession& s, MonitorSwitchRequestMsg request) {
    if (!s.activePath)
        return;
    if (s.monitorSwitchReplies.size() >= 16) {
        terminatePath(*s.activePath, "monitor switch reply overflow");
        return;
    }
    const auto finish = [&s, &request](MonitorSwitchStatus status) {
        s.monitorSwitchReplies.push_back({request.requestId, status});
    };
    if (!canManageMonitors(s)) {
        finish(MonitorSwitchStatus::Denied);
        return;
    }
    const auto monitors = media::enumerateMonitors();
    media::MonitorInfo target;
    bool found = false;
    for (const auto& info : monitors) {
        if (info.index == request.index) {
            target = info;
            found = true;
            break;
        }
    }
    if (!found) {
        finish(MonitorSwitchStatus::NotFound);
        return;
    }
    MonitorSwitchStatus status = MonitorSwitchStatus::Ok;
    bool reserved = false;
    {
        std::lock_guard lk(state.m);
        if (sessions.size() != 1 || state.monitor.owner) {
            status = MonitorSwitchStatus::Busy;
        }
#ifdef _WIN32
        else if (state.display.request || state.display.owner) {
            status = MonitorSwitchStatus::Busy;
        } else if (state.display.active || state.display.switched || state.display.recovering ||
                   state.display.revoked) {
            status = MonitorSwitchStatus::Conflict;
        }
#endif
        else if (monitorIsCurrent(target, state.currentMonitor)) {
            status = MonitorSwitchStatus::Ok;
        } else {
            auto& m = state.monitor;
            m.owner = s.id;
            m.revoked = false;
            m.targetIndex = request.index;
#ifdef _WIN32
            m.targetName.clear();
            m.targetId = wideToUtf8(target.monitorId);
#else
            m.targetName = target.name;
            m.targetId.clear();
#endif
            m.request = request;
            m.result.reset();
            m.bounds = {};
            ++state.displayGeneration;
            reserved = true;
        }
    }
    if (!reserved) {
        finish(status);
        return;
    }
    monitorPaused = true;
    onInputAuthorizationChanged(s);
}

void HostNetwork::revokeMonitor(uint64_t sid) {
    std::lock_guard lk(state.m);
    auto& m = state.monitor;
    if (m.owner == sid && !m.revoked) {
        m.revoked = true;
        monitorPaused = true;
        ++state.displayGeneration;
    }
}

void HostNetwork::pumpMonitor() {
    uint64_t overflowOwner = 0;
    {
        std::lock_guard lk(state.m);
        auto& m = state.monitor;
        if (m.owner) {
            const uint64_t ownerId = m.owner;
            auto* s = sessionById(ownerId);
            if (!m.revoked && (!s || !canManageMonitors(*s))) {
                m.revoked = true;
                if (!m.result) {
                    monitorPaused = true;
                    ++state.displayGeneration;
                }
            }
            if (m.result) {
                MonitorSwitchResultMsg result = *m.result;
                const bool switched = result.status == MonitorSwitchStatus::Ok;
                if (s && result.requestId) {
                    if (s->monitorSwitchReplies.size() >= 16)
                        overflowOwner = ownerId;
                    else
                        s->monitorSwitchReplies.push_back(result);
                }
                m.result.reset();
                m.request.reset();
                m.owner = 0;
                m.revoked = false;
                monitorPaused = false;
                if (switched) {
                    monRect = m.bounds;
                    if (s)
                        s->cursorSent = false;
                }
            }
        }
    }
    if (overflowOwner) {
        if (auto* overflow = sessionById(overflowOwner); overflow && overflow->activePath)
            terminatePath(*overflow->activePath, "monitor switch reply overflow");
    }
    for (auto& s : sessions) {
        auto* p = s->activePath;
        if (!p || p->drop)
            continue;
        while (!s->monitorListReplies.empty()) {
            uint8_t bytes[kMonitorListResultMax];
            const size_t n = writeMonitorListResult(bytes, s->monitorListReplies.front());
            if (!n) {
                s->monitorListReplies.pop_front();
                continue;
            }
            if (!p->ch.rtx.queue({bytes, n}))
                break;
            s->monitorListReplies.pop_front();
        }
        while (!s->monitorSwitchReplies.empty()) {
            uint8_t bytes[8];
            const size_t n = writeMonitorSwitchResult(bytes, s->monitorSwitchReplies.front());
            if (!n) {
                s->monitorSwitchReplies.pop_front();
                continue;
            }
            if (!p->ch.rtx.queue({bytes, n}))
                break;
            s->monitorSwitchReplies.pop_front();
        }
    }
}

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
    // A temporary password that rotates away cannot authenticate the next
    // reconnect, and a restart of the host process loses the in-memory owner
    // bookkeeping too. Hand the client a short-lived reconnect credential over
    // the encrypted channel; the service and the portable host both persist it
    // with the password. The client advertises kCapReconnect so older clients
    // never receive an unknown message.
    if (!managed && passwords.reconnectEnabled() && (s->clientAuthz.snapshot().caps & kCapReconnect)) {
        std::string token;
        if (p.sessionUsedReconnect && !p.reconnectToken.empty() &&
            passwords.extendReconnect(p.reconnectToken, Passwords::kReconnectTtlSeconds))
            token = p.reconnectToken;
        else
            token = passwords.issueReconnect();
        if (!token.empty()) {
            s->reconnectToken = std::move(token);
            const uint64_t halfTtlUs = static_cast<uint64_t>(Passwords::kReconnectTtlSeconds) * 1'000'000 / 2;
            // Queue before the SessionOpen reply: a client that sees the
            // session activate must already hold the credential for a host
            // restart that races the activation poll.
            s->nextReconnectRefreshUs = queueReconnectCredential(*s) ? nowUs() + halfTtlUs : nowUs() + 100'000;
        }
    }
    uint8_t reply[24];
    // Clipboard file transfer is not admitted through the managed file
    // admission/quota path, so a managed host does not advertise it at all;
    // text/PNG/HTML clipboard and ordinary file transfers are unchanged.
    const uint32_t sessionHostCaps = managed ? (hostCaps & ~kCapClipFiles) : hostCaps;
    const size_t n = buildSessionOpen(reply, sessionHostCaps, s->hostAllow, request.nonce);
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

bool HostNetwork::queueReconnectCredential(HostSession& s) {
    if (!s.activePath || s.activePath->drop || s.reconnectToken.empty())
        return false;
    const ReconnectCredentialMsg msg{Passwords::kReconnectTtlSeconds, s.reconnectToken};
    uint8_t buf[kReconnectCredentialHeaderSize + kReconnectCredentialMaxBytes];
    const size_t n = buildReconnectCredential(buf, msg);
    return n != 0 && s.activePath->ch.rtx.queue({buf, n}).has_value();
}

void HostNetwork::pumpReconnectCredentials(uint64_t now) {
    const uint64_t halfTtlUs = static_cast<uint64_t>(Passwords::kReconnectTtlSeconds) * 1'000'000 / 2;
    for (auto& s : sessions) {
        if (s->reconnectToken.empty() || !s->activePath || s->activePath->drop || now < s->nextReconnectRefreshUs)
            continue;
        if (!passwords.reconnectEnabled() ||
            !passwords.extendReconnect(s->reconnectToken, Passwords::kReconnectTtlSeconds)) {
            s->reconnectToken.clear();
            s->nextReconnectRefreshUs = 0;
            continue;
        }
        s->nextReconnectRefreshUs = queueReconnectCredential(*s) ? now + halfTtlUs : now + 100'000;
    }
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
    if (verdict == NegotiationVerdict::Installed) {
        remoteflash::log::info("session %llu client authorization rev %llu allow 0x%x\n",
                               static_cast<unsigned long long>(s->id), static_cast<unsigned long long>(upd.revision),
                               upd.allow);
    }
    if (reset) {
#ifdef _WIN32
        if (!canSwitchDisplay(*s))
            revokeDisplay(s->id);
#endif
        if (!canManageMonitors(*s))
            revokeMonitor(s->id);
        onInputAuthorizationChanged(*s);
        s->clipPngRx.reset();
        s->clipPngTx.reset();
        p.ch.rtx.discardPayloadTag(static_cast<uint8_t>(ReliableApp::ClipUpdate));
        invalidateClipAuth(*s);
        if (!(effective(*s) & kCapFileUpload)) {
            const UploadOwner uploads = uploadOwner(s->nonce, s->id);
            cancelFileAdmissions(s->id, 0, uploads);
            closeUploadBatches(uploads, 3);
            closeIncomingFiles(files, uploads);
            uploadStateDirty = true;
        }
        // Losing the browse permission closes the download handles and drops
        // the running listing of this session.
        if (!(effective(*s) & kCapFileBrowse)) {
            cancelFileAdmissions(s->id, 1);
            closeDownloadBatches(s->id, 3);
            browser.closeSession(s->id);
        }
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
    case ReliableApp::MonitorListRequest: {
        MonitorListRequestMsg request;
        if (readMonitorListRequest(msg, request) && s->activePath == &p)
            handleMonitorList(*s, request);
        return;
    }
    case ReliableApp::MonitorSwitchRequest: {
        MonitorSwitchRequestMsg request;
        if (readMonitorSwitchRequest(msg, request) && s->activePath == &p)
            handleMonitorSwitch(*s, request);
        return;
    }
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
    case ReliableApp::ClipFileGet: handleClipFileGet(*s, msg); return;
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
    } else {
        const auto owner = uploadOwner(s.nonce, s.id);
        const FileKey key{owner, r.fileId};
        const auto it = files.find(key);
        const bool known = it != files.end();
        FileMetaMsg header;
        FileChunkMsg chunk;
        bool isClip = false;
        if (meta) {
            if (parseFileMeta(msg, header))
                isClip = (header.flags & kFileMetaFlagClipboard) != 0;
        } else {
            if (known)
                isClip = (it->second.flags & kFileMetaFlagClipboard) != 0;
            else if (clipPulls.find(key) != clipPulls.end())
                isClip = true;
        }
        const bool clipPermitted = !managed && (hostCaps & kCapClipFiles) &&
                                   (s.clientAuthz.snapshot().caps & kCapClipFiles) &&
                                   (effective(s) & kCapClipToHost);
        const bool permitted = isClip ? clipPermitted : (effective(s) & kCapFileUpload) != 0;
        const auto maximum = policy.limits[ResourcePolicy::FileBytes];
        if (!permitted) {
            r.status = FileStatus::Rejected;
        } else if (isClip) {
            if (meta) {
                const auto pull = clipPulls.find(key);
                const uint64_t expectedChunks =
                    header.fileSize == 0 ? 0 : (header.fileSize + kFileChunkSize - 1) / kFileChunkSize;
                if (!parseFileMeta(msg, header) || !(header.flags & kFileMetaFlagClipboard) || !header.dir.empty() ||
                    pull == clipPulls.end() || header.fileSize != pull->second.fileSize ||
                    header.chunkCount != expectedChunks || header.fileSize > maximum ||
                    !fileBudget.permits(policy, s.batchBytes, known ? 0 : header.fileSize)) {
                    r.status = FileStatus::Rejected;
                } else {
                    r = handleFileMetaStaged(files, owner, msg, clipboardStagingDir());
                    if (r.status == FileStatus::Accepted) {
                        pull->second.startedUs = nowUs();
                        uploadStateDirty = true;
                        const auto fit = files.find(key);
                        if (fit != files.end() && fit->second.chunkCount == 0 && !fit->second.verifying)
                            completeClipPull(key, fit->second);
                    }
                }
            } else {
                r = handleFileChunk(files, owner, msg);
                if (r.status == FileStatus::Accepted) {
                    uploadStateDirty = true;
                    const auto fit = files.find(key);
                    if (fit != files.end() && fit->second.received == fit->second.chunkCount &&
                        (!fit->second.hasHash || fit->second.verified))
                        completeClipPull(key, fit->second);
                }
            }
        } else if (meta) {
            if (!managed) {
                if (parseFileMeta(msg, header) && header.fileSize <= maximum &&
                    fileBudget.permits(policy, s.batchBytes, known ? 0 : header.fileSize)) {
                    r = handleFileMeta(files, owner, msg);
                    if (r.status == FileStatus::Accepted)
                        uploadStateDirty = true;
                }
            } else {
                const FileUploadPlan plan = inspectFileMeta(files, owner, msg);
                const FileMetaContract contract = uploadContract(plan);
                if (!plan.ok || plan.fileSize > maximum) {
                    r.status = FileStatus::Rejected;
                } else if (known && !matchesFileUploadContract(it->second, plan)) {
                    // The owner/fileId already denotes a different upload
                    // contract. Reject the conflicting declaration and leave
                    // the original file, progress and reservation untouched.
                    r.status = FileStatus::Rejected;
                } else if (const auto batch = uploadBatches.find(key); batch != uploadBatches.end()) {
                    if (!known || batch->second.contract != contract ||
                        !matchesUploadContract(it->second, batch->second.contract)) {
                        r.status = FileStatus::Rejected;
                    } else {
                        // A same-contract metadata retry/resume inside an
                        // already admitted batch continues on that batch
                        // instead of requesting a second account reservation.
                        r = handleFileMetaStrict(files, owner, msg);
                        if (r.status != FileStatus::Accepted)
                            closeUploadBatch(key, 4);
                        else
                            uploadStateDirty = true;
                    }
                } else if (FileAdmission* pending = findFileAdmission(0, s.id, owner, r.fileId)) {
                    if (pending->contract != contract || pending->declared != plan.declared ||
                        pending->chunkCount != plan.chunkCount) {
                        r.status = FileStatus::Rejected;
                    } else {
                        relay.fileBatchReport(pending->id.data(), pending->direction, 0, pending->declared, 0);
                        return;
                    }
                } else if (!fileBudget.permits(policy, s.batchBytes, known ? 0 : plan.fileSize)) {
                    r.status = FileStatus::Rejected;
                } else {
                    requestFileAdmission(s, 0, r.fileId, owner, plan.declared, plan.chunkCount, msg, contract);
                    return;
                }
            }
        } else if (!managed) {
            r = handleFileChunk(files, owner, msg);
            if (r.status == FileStatus::Accepted)
                uploadStateDirty = true;
        } else {
            const auto batch = uploadBatches.find(key);
            if (!known || batch == uploadBatches.end() || it->second.retiredAtUs != 0 ||
                !matchesUploadContract(it->second, batch->second.contract) || it->second.fileSize > maximum ||
                !parseFileChunk(msg, chunk) || chunk.chunkIndex >= it->second.chunkCount) {
                r.status = FileStatus::Rejected;
            } else {
                const IncomingFile& f = it->second;
                const bool duplicate = f.bitmap[chunk.chunkIndex / 64] & (1ull << (chunk.chunkIndex % 64));
                const size_t expected =
                    chunk.chunkIndex == f.chunkCount - 1
                        ? static_cast<size_t>(f.fileSize - static_cast<uint64_t>(chunk.chunkIndex) * kFileChunkSize)
                        : kFileChunkSize;
                const bool wrongSize = chunk.data.size() != expected;
                if (batch->second.state > 2 || (batch->second.state == 2 && !duplicate)) {
                    r.status = FileStatus::Rejected;
                } else if (duplicate || wrongSize ||
                           (fileBudget.ready(s.route, true, nowUs()) &&
                            fileBudget.permits(policy, s.batchBytes, chunk.data.size()))) {
                    if (!duplicate && !wrongSize) {
                        s.activityUs = nowUs();
                        if (!fileBudget.charge(policy, s.route, true, chunk.data.size(), s.activityUs, policy.serial)) {
                            // Housekeeping closes sessions outside the upload queue iteration.
                            remoteflash::log::error("cannot persist file quota\n");
                            return;
                        }
                        s.batchBytes += chunk.data.size();
                    }
                    r = handleFileChunk(files, owner, msg);
                    if (r.status == FileStatus::Accepted && !duplicate) {
                        uploadStateDirty = true;
                        const auto fit = files.find(key);
                        const bool complete = fit != files.end() && fit->second.received == fit->second.chunkCount;
                        progressUploadBatch(key, chunk.data.size(), complete);
                        if (fit != files.end() && complete && fit->second.hasHash && fit->second.verified)
                            sendFileVerifyResult(s, key.fileId, FileVerifyStatus::Ok);
                    } else if (r.status == FileStatus::Failed) {
                        closeUploadBatch(key, 4);
                    }
                }
            }
        }
    }
    if (!s.activePath)
        return;
    uint8_t out[32];
    const size_t n = buildFileResult(out, r.fileId, r.part, r.status);
    if (n)
        s.activePath->ch.rtx.queue({out, n});
    if (meta && r.status == FileStatus::Accepted) {
        queueFileResume(s, r.fileId);
        const auto fit = files.find(FileKey{uploadOwner(s.nonce, s.id), r.fileId});
        if (fit != files.end() && fit->second.received == fit->second.chunkCount && fit->second.hasHash &&
            fit->second.verified && !(fit->second.flags & kFileMetaFlagClipboard))
            sendFileVerifyResult(s, r.fileId, FileVerifyStatus::Ok);
    }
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
    SessionFileTransport tx(s, policy, fileBudget, *this);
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
    SessionFileTransport tx(s, policy, fileBudget, *this);
    if (req.auth.senderAllowRev < s.clientAuthz.revision() || req.auth.receiverAllowRev < s.hostAllowRev ||
        !(effective(s) & kCapFileBrowse) || !policy.has(ResourcePolicy::Download) ||
        !policy.limits[ResourcePolicy::DownloadKbps] || !policy.paths[s.route].file) {
        browser.denyFileGet(s.id, req.transferId, tx);
        return;
    }
    if (managed) {
        const FileGetInfo info = browser.inspectFileGet(req, tx);
        const FileMetaContract contract = downloadContract(info);
        if (FileAdmission* pending = findFileAdmission(1, s.id, UploadOwner{}, req.transferId)) {
            if (info.status == FileGetStatus::Ok && pending->contract == contract &&
                info.remainingBytes() == pending->declared && info.remainingChunks() == pending->chunkCount) {
                relay.fileBatchReport(pending->id.data(), pending->direction, 0, pending->declared, 0);
                return;
            }
            if (info.status != FileGetStatus::Ok)
                browser.onFileGet(req, s.id, tx);
            else
                sendDownloadFeedback(s, req.transferId);
            return;
        }
        if (info.status != FileGetStatus::Ok) {
            // Preserve the precise local refusal (not found, directory,
            // denied by policy, ...) instead of opening an admission.
            browser.onFileGet(req, s.id, tx);
            return;
        }
        const std::string key = downloadBatchKey(s.id, req.transferId);
        if (const auto active = downloadBatches.find(key); active != downloadBatches.end()) {
            if (active->second.contract != contract) {
                sendDownloadFeedback(s, req.transferId);
                return;
            }
            // Same-contract retry continues under the existing admission.
            browser.onFileGet(req, s.id, tx);
            return;
        }
        requestFileAdmission(s, 1, req.transferId, UploadOwner{}, info.remainingBytes(), info.remainingChunks(), msg,
                             contract);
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
    onDownloadAck(s.id, ack.transferId, ack.chunkIndex, ack.status);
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
    if (ctl.action == static_cast<uint8_t>(FileCtlAction::Cancel) &&
        cancelFileAdmission(1, s.id, UploadOwner{}, ctl.transferId))
        return;
    if (browser.hasDownload(s.id, ctl.transferId)) {
        const uint32_t need = browser.isClipboardDownload(s.id, ctl.transferId) ? kCapClipFromHost : kCapFileBrowse;
        if (!(effective(s) & need))
            return;
        if (ctl.action == static_cast<uint8_t>(FileCtlAction::Cancel))
            closeDownloadBatch(s.id, ctl.transferId, 3);
        browser.onFileCtl(ctl, s.id);
        return;
    }
    if (ctl.action != static_cast<uint8_t>(FileCtlAction::Cancel))
        return;  // uploads only support a cancel
    const UploadOwner owner = uploadOwner(s.nonce, s.id);
    const auto fit = files.find(FileKey{owner, ctl.transferId});
    const bool clipStaging = fit != files.end() && (fit->second.flags & kFileMetaFlagClipboard) != 0;
    if (!(effective(s) & (clipStaging ? kCapClipToHost : kCapFileUpload)))
        return;
    if (auto ctx = clipPulls.find(FileKey{owner, ctl.transferId}); ctx != clipPulls.end()) {
        if (ctx->second.bridge)
            ctx->second.bridge->fail(ctx->second.index);
        clipPulls.erase(ctx);
    }
    cancelFileAdmission(0, s.id, owner, ctl.transferId);
    closeUploadBatch({owner, ctl.transferId}, 3);
    cancelIncomingFile(files, owner, ctl.transferId);
    uploadStateDirty = true;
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
    SessionFileTransport tx(s, policy, fileBudget, *this);
    if (req.auth.senderAllowRev < s.clientAuthz.revision() || req.auth.receiverAllowRev < s.hostAllowRev ||
        !(effective(s) & kCapFileModify) || !policy.has(ResourcePolicy::RemoveFile + req.op - 1)) {
        browser.denyFileOp(s.id, req.requestId, tx);
        return;
    }
    browser.onFileOp(req, s.id, tx);
}

void HostNetwork::invalidateClipAuth(HostSession& s) {
    if (s.clipAuthToken)
        s.clipAuthToken->store(false, std::memory_order_relaxed);
    s.clipAuthToken = std::make_shared<std::atomic<bool>>(true);
    revokeClipboardFilesForSession(s.id, true);
}

bool HostNetwork::validClipFilePermission(const HostSession& s, uint8_t mode) const {
    if (mode == static_cast<uint8_t>(ClipMode::Png))
        return (s.clientAuthz.snapshot().caps & kCapClipPng) != 0;
    if (mode == static_cast<uint8_t>(ClipMode::Files))
        return !managed && (hostCaps & kCapClipFiles) && (s.clientAuthz.snapshot().caps & kCapClipFiles);
    if (mode == static_cast<uint8_t>(ClipMode::Html))
        return (hostCaps & kCapClipHtml) && (s.clientAuthz.snapshot().caps & kCapClipHtml);
    return true;
}

void HostNetwork::revokeClipboardFilesForSession(uint64_t sessionId, bool revokeAuth) {
    (void)revokeAuth;
    if (HostSession* s = sessionById(sessionId); s && s->clipFileBridge) {
        s->clipFileBridge->cancelAll();
        s->clipFileBridge.reset();
    }
    std::string staging;
    for (auto it = clipPulls.begin(); it != clipPulls.end();) {
        if (it->second.sessionId == sessionId) {
            if (it->second.bridge)
                it->second.bridge->fail(it->second.index);
            if (staging.empty())
                staging = utf8Path(clipboardStagingDir());
            it = clipPulls.erase(it);
        } else {
            ++it;
        }
    }
    {
        std::lock_guard lk(clip.m);
        if (clip.activeFileBridge && clip.activeFileSessionId == sessionId) {
            clip.activeFileBridge->cancelAll();
            clip.activeFileBridge.reset();
            clip.activeFileSessionId = 0;
            clip.appliedSourceSessionId = 0;
            clip.appliedMode = static_cast<uint8_t>(ClipMode::Clear);
            clip.clearRemoteFiles = true;
        } else if (clip.appliedMode == static_cast<uint8_t>(ClipMode::Files) &&
                   clip.appliedSourceSessionId == sessionId) {
            clip.clearRemoteFiles = true;
        }
    }
}

void HostNetwork::handleClipUpdate(HostSession& s, std::vector<uint8_t>& msg) {
    ClipUpdateMsg update;
    if (!parseClipUpdate(msg, update))
        return;
    ClipStatus status = ClipStatus::Applied;
    bool apply = true;
    const bool png = update.mode == static_cast<uint8_t>(ClipMode::Png);
    const bool filesMode = update.mode == static_cast<uint8_t>(ClipMode::Files);
    const bool permitted = (effective(s) & kCapClipToHost) && validClipFilePermission(s, update.mode);
    switch (classifyClipAuth(update.auth, s.clientAuthz.revision(), s.hostAllowRev, permitted)) {
    case ClipAuthVerdict::Future: stashFuture(s, msg, nowUs()); return;
    case ClipAuthVerdict::Stale:
        status = ClipStatus::Stale;
        apply = false;
        break;
    case ClipAuthVerdict::Denied:
        status = ClipStatus::Denied;
        apply = false;
        break;
    case ClipAuthVerdict::Apply: break;
    }
    if (apply) {
        const ClipVersionState current{s.currentClipClock, s.currentClipOrigin, s.currentClipStatus,
                                       s.currentClipPending};
        ClipStatus duplicate = ClipStatus::Applied;
        switch (classifyClipVersion(current, update.clock, ClipOrigin::Client, duplicate)) {
        case ClipVersionVerdict::Pending:
            // The first copy is still queued/in progress on the OS clipboard
            // worker; its completion sends the one authoritative result.
            return;
        case ClipVersionVerdict::Duplicate:
            status = duplicate;
            apply = false;
            break;
        case ClipVersionVerdict::Stale:
            status = ClipStatus::Stale;
            apply = false;
            break;
        case ClipVersionVerdict::Apply: break;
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
        std::shared_ptr<ClipFileBridge> bridge;
        if (filesMode) {
            if (update.files.empty())
                return;
            if (s.clipFileBridge)
                s.clipFileBridge->cancelAll();
            bridge = std::make_shared<ClipFileBridge>(update.clock, s.clipAuthToken, update.files);
            s.clipFileBridge = bridge;
        } else if (s.clipFileBridge) {
            s.clipFileBridge->cancelAll();
            s.clipFileBridge.reset();
        }
        s.clipClock.observeRemote(update.clock);
        s.currentClipClock = update.clock;
        s.currentClipOrigin = ClipOrigin::Client;
        s.currentClipStatus = static_cast<uint8_t>(ClipStatus::Applied);
        s.currentClipPending = true;
        std::lock_guard lk(clip.m);
        clip.incoming.push_back({s.id, update.clock, update.mode, std::move(data), s.clipAuthToken, bridge});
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

void HostNetwork::publishClipToSession(HostSession& s, uint8_t mode, const std::string& data,
                                       const std::vector<std::string>* filePaths, const std::string& html) {
    if (!s.activePath || !(effective(s) & kCapClipFromHost))
        return;
    const bool peerHtml = (hostCaps & kCapClipHtml) && (s.clientAuthz.snapshot().caps & kCapClipHtml);
    uint8_t outMode = mode;
    std::string outData = data;
    if (mode == static_cast<uint8_t>(ClipMode::Text) && !html.empty() && peerHtml) {
        std::vector<uint8_t> encoded(kClipTextMaxBytes);
        const size_t len = buildClipHtmlPayload(encoded, data, html);
        if (len) {
            outMode = static_cast<uint8_t>(ClipMode::Html);
            outData.assign(reinterpret_cast<const char*>(encoded.data()), len);
        }
    } else if (mode == static_cast<uint8_t>(ClipMode::Html)) {
        std::string plainText;
        std::string richHtml;
        if (!parseClipHtmlPayload({reinterpret_cast<const uint8_t*>(data.data()), data.size()}, plainText, richHtml))
            return;
        if (!peerHtml) {
            // An older client keeps receiving the plain text instead of an
            // unknown clipboard mode.
            outMode = static_cast<uint8_t>(ClipMode::Text);
            outData = plainText;
        }
    }
    const bool png = outMode == static_cast<uint8_t>(ClipMode::Png);
    const bool sendFiles = outMode == static_cast<uint8_t>(ClipMode::Files);
    if (png &&
        (!(s.clientAuthz.snapshot().caps & kCapClipPng) || outData.size() > kClipPngMaxBytes || !isClipboardPng(outData)))
        return;
    if (sendFiles) {
        if (managed || !(hostCaps & kCapClipFiles) || !(s.clientAuthz.snapshot().caps & kCapClipFiles) ||
            !filePaths)
            return;
        std::vector<ClipFileDesc> descriptors;
        if (!parseClipFileList({reinterpret_cast<const uint8_t*>(outData.data()), outData.size()}, descriptors) ||
            descriptors.size() != filePaths->size())
            return;
        s.clipFileDescriptors = std::move(descriptors);
        s.clipFilePaths = *filePaths;
    } else {
        s.clipFileClock = 0;
        s.clipFileDescriptors.clear();
        s.clipFilePaths.clear();
    }
    const uint64_t clock = s.clipClock.publish();
    if (sendFiles)
        s.clipFileClock = clock;
    s.currentClipClock = clock;
    s.currentClipOrigin = ClipOrigin::Host;
    s.currentClipStatus = static_cast<uint8_t>(ClipStatus::Applied);
    const AllowAuth auth{s.hostAllowRev, s.clientAuthz.revision()};
    s.clipPngTx.reset();
    if (png) {
        s.clipPngTx.begin(clock, auth, outData);
        return;
    }
    std::vector<uint8_t> m(1 + kAllowAuthSize + 8 + 1 + outData.size());
    const size_t n = buildClipUpdate(m, auth, clock, static_cast<ClipMode>(outMode),
                                     {reinterpret_cast<const uint8_t*>(outData.data()), outData.size()});
    if (n)
        s.activePath->ch.rtx.queue(std::span<const uint8_t>(m.data(), n));
}

void HostNetwork::publishClipFiles(const LocalClip& item) {
    if (item.mode != static_cast<uint8_t>(ClipMode::Files) || item.files.empty() ||
        item.filePaths.size() != item.files.size())
        return;
    for (auto& s : sessions)
        publishClipToSession(*s, item.mode, item.data, &item.filePaths);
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
        if (item.mode == static_cast<uint8_t>(ClipMode::Files))
            publishClipFiles(item);
        else {
            for (auto& s : sessions)
                publishClipToSession(*s, item.mode, item.data, nullptr, item.html);
        }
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
        if (HostSession* origin = sessionById(result.sessionId)) {
            if (origin->currentClipClock == result.clock && origin->currentClipOrigin == ClipOrigin::Client) {
                origin->currentClipPending = false;
                origin->currentClipStatus = result.status;
            }
            queueClipResult(*origin, result.clock, static_cast<ClipStatus>(result.status));
            if (result.mode == static_cast<uint8_t>(ClipMode::Files) &&
                result.status != static_cast<uint8_t>(ClipStatus::Applied) && origin->clipFileBridge &&
                origin->clipFileBridge->clock() == result.clock) {
                origin->clipFileBridge->cancelAll();
                origin->clipFileBridge.reset();
            }
        }
        if (result.status == static_cast<uint8_t>(ClipStatus::Applied) &&
            result.mode != static_cast<uint8_t>(ClipMode::Files)) {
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
    pumpClipboardFiles(nowUs());
}

void HostNetwork::handleClipFileGet(HostSession& s, std::vector<uint8_t>& msg) {
    ClipFileGetMsg req;
    if (!parseClipFileGet(msg, req))
        return;
    if (req.auth.senderAllowRev > s.clientAuthz.revision()) {
        stashFuture(s, msg, nowUs());
        return;
    }
    if (!s.activePath)
        return;
    SessionFileTransport tx(s, policy, fileBudget, *this);
    const bool permitted = (effective(s) & kCapClipFromHost) &&
                           validClipFilePermission(s, static_cast<uint8_t>(ClipMode::Files)) &&
                           req.auth.senderAllowRev == s.clientAuthz.revision() &&
                           req.auth.receiverAllowRev == s.hostAllowRev;
    if (!permitted || req.clock == 0 || req.clock != s.clipFileClock ||
        req.index >= s.clipFileDescriptors.size() || req.index >= s.clipFilePaths.size() ||
        s.clipFileDescriptors[req.index].isDirectory()) {
        browser.denyFileGet(s.id, req.transferId, tx);
        return;
    }
    const ClipFileDesc& desc = s.clipFileDescriptors[req.index];
    browser.onClipFileGet(s.id, req.transferId, s.clipFilePaths[req.index], desc.size,
                          baseNameOf(desc.name), tx);
}

void HostNetwork::cleanupClipboardStaging() {
    std::error_code ec;
    std::filesystem::remove_all(clipboardStagingDir(), ec);
    for (auto& [key, pull] : clipPulls) {
        if (pull.bridge)
            pull.bridge->fail(pull.index);
    }
    clipPulls.clear();
    for (auto it = files.begin(); it != files.end();) {
        if ((it->second.flags & kFileMetaFlagClipboard) != 0) {
            if (it->second.out.is_open())
                it->second.out.close();
            it = files.erase(it);
            uploadStateDirty = true;
        } else {
            ++it;
        }
    }
}

void HostNetwork::pumpClipboardFiles(uint64_t now) {
    std::shared_ptr<ClipFileBridge> bridge;
    uint64_t sid = 0;
    {
        std::lock_guard lk(clip.m);
        bridge = clip.activeFileBridge;
        sid = clip.activeFileSessionId;
        if (bridge && !bridge->authorized()) {
            clip.clearRemoteFiles = true;
            clip.activeFileBridge.reset();
            clip.activeFileSessionId = 0;
            bridge->cancelAll();
            bridge.reset();
        }
    }
    if (bridge != lastPumpedClipBridge) {
        // The previous remote clipboard file set is gone (local copy, new
        // clipboard version, or session end): drop its staged files.
        lastPumpedClipBridge = bridge;
        cleanupClipboardStaging();
    }
    HostSession* s = sessionById(sid);
    const bool allowed = !managed && s && s->activePath && (effective(*s) & kCapClipToHost) &&
                         (s->clientAuthz.snapshot().caps & kCapClipFiles) && (hostCaps & kCapClipFiles);
    if (bridge && allowed) {
        size_t active = 0;
        for (const auto& [key, pull] : clipPulls)
            if (pull.sessionId == sid)
                ++active;
        while (active < 2) {
            uint32_t index = 0;
            if (!bridge->nextPending(index))
                break;
            if (index >= bridge->descriptors().size() || bridge->descriptors()[index].isDirectory() ||
                bridge->descriptors()[index].size > policy.limits[ResourcePolicy::FileBytes] ||
                !fileBudget.permits(policy, s->batchBytes, bridge->descriptors()[index].size)) {
                bridge->fail(index);
                continue;
            }
            uint32_t pullId = nextClipPullId++;
            if (pullId < kClipPullIdHighBit || pullId == 0xffffffffu)
                pullId = nextClipPullId = kClipPullIdHighBit + 1;
            ClipFilePullMsg req;
            req.auth = {s->hostAllowRev, s->clientAuthz.revision()};
            req.transferId = pullId;
            req.clock = bridge->clock();
            req.index = index;
            uint8_t buf[1 + kClipFileRequestBodySize];
            const size_t n = buildClipFilePull(buf, req);
            if (!n || !s->activePath->ch.rtx.queue({buf, n}))
                break;
            bridge->markActive(index, pullId);
            ClipPull pull;
            pull.sessionId = sid;
            pull.clock = bridge->clock();
            pull.index = index;
            pull.bridge = bridge;
            pull.displayName = baseNameOf(bridge->descriptors()[index].name);
            pull.fileSize = bridge->descriptors()[index].size;
            pull.startedUs = now;
            clipPulls.emplace(FileKey{uploadOwner(s->nonce, s->id), pullId}, std::move(pull));
            ++active;
        }
    } else if (bridge) {
        uint32_t index = 0;
        while (bridge->nextPending(index))
            bridge->fail(index);
    }
    for (auto it = clipPulls.begin(); it != clipPulls.end();) {
        const auto fit = files.find(it->first);
        const bool timedOut =
            fit == files.end() ? now - it->second.startedUs > 30'000'000
                               : now - fit->second.lastTouchedUs > 30'000'000;
        if (timedOut) {
            if (it->second.bridge)
                it->second.bridge->fail(it->second.index);
            cancelIncomingFile(files, it->first.owner, it->first.fileId);
            it = clipPulls.erase(it);
        } else {
            ++it;
        }
    }
}

void HostNetwork::sendFileVerifyResult(HostSession& s, uint32_t fileId, FileVerifyStatus status) {
    if (!s.activePath) {
        s.pendingVerifyResults.push(fileId, static_cast<uint8_t>(status));
        return;
    }
    uint8_t out[16];
    const size_t n = buildFileVerifyResult(out, fileId, status);
    if (n && s.pendingVerifyResults.empty() && s.activePath->ch.rtx.queue({out, n}))
        return;
    s.pendingVerifyResults.push(fileId, static_cast<uint8_t>(status));
}

void HostNetwork::pumpFileVerifyResults() {
    for (auto& s : sessions) {
        if (!s->activePath || s->activePath->drop || s->pendingVerifyResults.empty())
            continue;
        while (!s->pendingVerifyResults.empty()) {
            const auto item = s->pendingVerifyResults.front();
            uint8_t out[16];
            const size_t n = buildFileVerifyResult(out, item.fileId, static_cast<FileVerifyStatus>(item.status));
            if (!n || !s->activePath->ch.rtx.queue({out, n}))
                break;
            s->pendingVerifyResults.pop_front();
        }
    }
}

void HostNetwork::completeClipPull(const FileKey& key, const IncomingFile& file) {
    auto it = clipPulls.find(key);
    if (it == clipPulls.end())
        return;
    if (it->second.bridge)
        it->second.bridge->complete(it->second.index, utf8Path(file.path));
    clipPulls.erase(it);
}

void HostNetwork::failClipPull(const FileKey& key) {
    auto it = clipPulls.find(key);
    if (it == clipPulls.end())
        return;
    if (it->second.bridge)
        it->second.bridge->fail(it->second.index);
    cancelIncomingFile(files, key.owner, key.fileId);
    clipPulls.erase(it);
}

void HostNetwork::removeClipPull(const FileKey& key) {
    clipPulls.erase(key);
}

void HostNetwork::pumpFileVerifications(uint64_t now) {
    (void)now;
    size_t seen = 0;
    for (auto it = files.begin(); it != files.end();) {
        if (!it->second.verifying) {
            ++it;
            continue;
        }
        if (seen >= 2)  // bound work per tick
            break;
        ++seen;
        IncomingFile& f = it->second;
        bool done = false;
        bool matched = false;
        verifyIncomingFile(f, 256 * 1024, done, matched);
        if (!done) {
            ++it;
            continue;
        }
        HostSession* ownerSession = nullptr;
        for (auto& s : sessions) {
            if ((it->first.owner.bySession && s->id == it->first.owner.id) ||
                (!it->first.owner.bySession && s->nonce == it->first.owner.id)) {
                ownerSession = s.get();
                break;
            }
        }
        const FileKey key = it->first;
        if (matched) {
            remoteflash::log::info("file transfer: %s verified (%llu bytes)\n", f.displayName.c_str(),
                                   static_cast<unsigned long long>(f.fileSize));
            uploadStateDirty = true;
            if (f.flags & kFileMetaFlagClipboard) {
                completeClipPull(key, f);
            } else if (ownerSession) {
                sendFileVerifyResult(*ownerSession, key.fileId, FileVerifyStatus::Ok);
            }
            ++it;
        } else {
            remoteflash::log::warn("file transfer: %s failed hash verification\n", f.displayName.c_str());
            if (f.flags & kFileMetaFlagClipboard) {
                failClipPull(key);
                it = files.begin();  // erase invalidated our iterator
            } else {
                if (ownerSession)
                    sendFileVerifyResult(*ownerSession, key.fileId, FileVerifyStatus::Mismatch);
                UserImpersonation imp;
                if (imp.ok()) {
                    std::error_code ec;
                    std::filesystem::remove(f.path, ec);
                }
                it = files.erase(it);
                uploadStateDirty = true;
            }
        }
    }
}
