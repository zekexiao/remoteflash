// Ordered input execution on the host: authorization gating, the exact point
// where pointer moves are released behind a pending button op, and the
// versioned-paste handoff to the clipboard module.

#include <algorithm>

#include "clipboard_sync.h"
#include "host_network_impl.h"
#include "input_backend.h"
#include "input_inject.h"
#include "remoteflash/clock.h"

void HostNetwork::onInputAuthorizationChanged(HostSession& s) {
    // Keep reliable ops: they may already be acknowledged and still need to
    // consume their sequence numbers. The pipeline rechecks their revisions.
    s.pendingMove.reset();
    s.lastPointerSeq = 0;
    injectReleaseAllHeld(s.id);
}

void HostNetwork::applyPendingMove(HostSession& s) {
    if (!s.pendingMove || !s.activePath || inputPaused())
        return;
    if (s.pendingMove->afterOp == 0 || s.pendingMove->afterOp <= s.lastConsumedSeq) {
        injectPointerMove(s.pendingMove->x, s.pendingMove->y, monRect);
        s.pendingMove.reset();
    }
}

void HostNetwork::executeOp(HostSession& s, const std::vector<uint8_t>& msg) {
    InputOpMsg op;
    if (!parseInputOp(msg, op))
        return;
    if (op.kind != InputOpKind::ReleaseAll)
        s.activityUs = nowUs();
    if (op.kind == InputOpKind::Paste) {
        queuePasteResult(s, op.seq, doPaste(s, op.clock));
        return;
    }
    injectInputOp(s.id, op, monRect);
    if (op.kind == InputOpKind::Button || op.kind == InputOpKind::Wheel) {
        s.lastPointerSeq = std::max(s.lastPointerSeq, op.pointerSeq);
        if (s.pendingMove && s.pendingMove->pointerSeq <= op.pointerSeq)
            s.pendingMove.reset();
        applyPendingMove(s);
    }
}

InputPipeline::Verdict HostNetwork::gate(const HostSession& s, uint64_t seq, const std::vector<uint8_t>& msg) const {
    (void)seq;
    InputOpMsg op;
    if (!parseInputOp(msg, op))
        return InputPipeline::Verdict::ConsumeStale;
    if (op.kind == InputOpKind::ReleaseAll)
        return InputPipeline::Verdict::Execute;  // cleanup is always allowed
    if (inputPaused())
        return InputPipeline::Verdict::ConsumeStale;
    if (op.auth.senderAllowRev > s.clientAuthz.revision())
        return InputPipeline::Verdict::Wait;  // AllowUpdate not here yet
    if (op.auth.receiverAllowRev > s.hostAllowRev)
        return InputPipeline::Verdict::Wait;
    if (op.auth.senderAllowRev < s.clientAuthz.revision() || op.auth.receiverAllowRev < s.hostAllowRev)
        return InputPipeline::Verdict::ConsumeStale;  // consume in order, never execute
    uint32_t required = 0;
    switch (op.kind) {
    case InputOpKind::Key: required = kCapKeyPhysical; break;
    case InputOpKind::CommitText:
    case InputOpKind::Edit: required = kCapTextEdit; break;
    case InputOpKind::Button:
    case InputOpKind::Wheel: required = kCapPointer; break;
    case InputOpKind::Paste: required = kCapPasteVersioned; break;
    case InputOpKind::SecureAttention:
        if (!(hostCaps & kCapSecureAttention) || !input_backend::secureAttentionAvailable())
            return InputPipeline::Verdict::ConsumeStale;
        required = kCapKeyPhysical;
        break;
    default: break;
    }
    return (effective(s) & required) ? InputPipeline::Verdict::Execute : InputPipeline::Verdict::ConsumeStale;
}

void HostNetwork::runInputPipeline(HostSession& s, uint64_t now) {
    std::vector<std::vector<uint8_t>> executed;
    bool fatal = false;
    s.inputPipe.tick(
        now, [this, &s](uint64_t seq, const std::vector<uint8_t>& m) { return gate(s, seq, m); }, executed, fatal);
    if (fatal) {
        if (s.activePath)
            terminatePath(*s.activePath, "input sequence gap");
        return;
    }
    for (const auto& msg : executed)
        executeOp(s, msg);
    s.lastConsumedSeq = std::max(s.lastConsumedSeq, s.inputPipe.nextSeq() - 1);
    applyPendingMove(s);
}

void HostNetwork::handlePointerMove(HostPath& p, const PointerMoveMsg& move) {
    HostSession* s = sessionForPath(p);
    if (!s)
        return;
    if (move.auth.senderAllowRev != s->clientAuthz.revision() || move.auth.receiverAllowRev != s->hostAllowRev)
        return;
    if (inputPaused() || !(effective(*s) & kCapPointer))
        return;
    if (move.pointerSeq <= s->lastPointerSeq)
        return;
    s->activityUs = nowUs();
    s->lastPointerSeq = move.pointerSeq;
    if (move.afterOp == 0 || move.afterOp <= s->lastConsumedSeq) {
        injectPointerMove(move.x, move.y, monRect);
        if (s->pendingMove && s->pendingMove->pointerSeq <= move.pointerSeq)
            s->pendingMove.reset();
    } else if (!s->pendingMove || move.pointerSeq >= s->pendingMove->pointerSeq) {
        s->pendingMove = move;
    }
}

void HostNetwork::queuePasteResult(HostSession& s, uint64_t seq, PasteStatus status) {
    if (!s.activePath)
        return;
    uint8_t m[32];
    const size_t n = buildPasteResult(m, seq, status);
    if (n)
        s.activePath->ch.rtx.queue({m, n});
}

PasteStatus HostNetwork::doPaste(const HostSession& s, uint64_t clock) {
    if (!(effective(s) & kCapPasteVersioned))
        return PasteStatus::Denied;
    std::lock_guard lk(clip.m);
    if (!clipVersionPasteable(clip.appliedSessionId, s.id, clip.appliedClock, clock, clip.appliedLocalGen,
                              clip.localGen))
        return PasteStatus::Stale;
    injectPasteShortcut();
    return PasteStatus::Committed;
}
