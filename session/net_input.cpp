// Client -> host input: the ordered InputOp stream and the latest-wins
// realtime pointer slot. Sequence numbers are assigned only when the reliable
// layer accepts a message, so a full window can never leave a permanent hole.

#include "net_session.h"

namespace remoteflash {

void StreamClient::NetSession::pumpInput(Candidate& c) {
    // Ordered InputOp stream: the sequence number is assigned only when
    // the reliable layer accepts the message, so a full window leaves no
    // permanent hole in the sequence space.
    for (;;) {
        OpDesc desc;
        {
            std::lock_guard lk(client.inputMutex_);
            if (client.opIn_.empty())
                break;
            desc = client.opIn_.front();
        }
        AllowAuth auth{localAllowRev, c.host.revision()};
        uint8_t buf[48 + kCommitTextMaxBytes];
        size_t n = 0;
        switch (desc.kind) {
        case InputOpKind::Key: n = buildInputOpKey(buf, auth, nextInputSeq, desc.page, desc.usage, desc.down); break;
        case InputOpKind::CommitText:
            n = buildInputOpCommitText(buf, auth, nextInputSeq,
                                       {reinterpret_cast<const uint8_t*>(desc.text.data()), desc.text.size()});
            break;
        case InputOpKind::Edit: n = buildInputOpEdit(buf, auth, nextInputSeq, desc.action); break;
        case InputOpKind::Button:
            n = buildInputOpButton(buf, auth, nextInputSeq, desc.button, desc.down, desc.x, desc.y, nextPointerSeq - 1);
            break;
        case InputOpKind::Wheel:
            n = buildInputOpWheel(buf, auth, nextInputSeq, desc.dx, desc.dy, desc.x, desc.y, nextPointerSeq - 1);
            break;
        case InputOpKind::ReleaseAll: n = buildInputOpReleaseAll(buf, auth, nextInputSeq); break;
        case InputOpKind::Paste: n = buildInputOpPaste(buf, auth, nextInputSeq, desc.clock); break;
        case InputOpKind::SecureAttention: n = buildInputOpSecureAttention(buf, auth, nextInputSeq); break;
        }
        if (n == 0) {
            std::lock_guard lk(client.inputMutex_);
            if (!client.opIn_.empty() && client.opIn_.front().kind == desc.kind)
                client.opIn_.pop_front();  // oversized / malformed: drop the whole op
            continue;
        }
        if (!c.ch.rtx.queue({buf, n}))
            break;  // window full: the op keeps its place, retried next tick
        {
            std::lock_guard lk(client.inputMutex_);
            client.opIn_.pop_front();
        }
        if (desc.kind == InputOpKind::Button)
            lastButtonOpSeq = nextInputSeq;
        ++nextInputSeq;
    }
}

void StreamClient::NetSession::pumpPointerMove(Candidate& c) {
    // Realtime pointer position: latest-wins, never a reliable op.
    bool moveDirty = false;
    uint16_t mx = 0, my = 0;
    {
        std::lock_guard lk(client.moveMutex_);
        if (client.moveDirty_) {
            moveDirty = true;
            mx = client.moveX_;
            my = client.moveY_;
            client.moveDirty_ = false;
        }
    }
    if (moveDirty && (client.effectiveAllow_.load() & kCapPointer)) {
        PointerMoveMsg pm;
        pm.auth.senderAllowRev = localAllowRev;
        pm.auth.receiverAllowRev = c.host.revision();
        pm.pointerSeq = nextPointerSeq++;
        pm.x = mx;
        pm.y = my;
        pm.afterOp = lastButtonOpSeq;
        sendMessage(c, pm);
    }
}

}  // namespace remoteflash
