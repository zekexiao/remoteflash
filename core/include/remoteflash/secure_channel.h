#pragma once

#include <cstdint>
#include <cstring>
#include <optional>
#include <span>
#include <vector>

#include "remoteflash/crypto.h"
#include "remoteflash/protocol.h"
#include "remoteflash/reliable.h"
#include "remoteflash/replay_window.h"

namespace remoteflash {

// Per-path session channel shared by the host paths and the client
// candidates: the derived keys, the control send sequence, the per-channel
// replay windows and the reliable message streams. Single-threaded; it lives
// on the network loop like the path that owns it. Transport (UDP endpoint or
// TCP connection) stays with the owner.
struct SecureChannel {
    SessionKeys keys;
    bool encrypted = false;  // keys are derived and authenticated traffic is expected
    uint64_t seqTx = 0;      // control-channel packet sequence
    ReplayWindow ctrlReplay;
    ReplayWindow vidReplay;
    ReliableTx rtx;
    ReliableRx rrx;

    // New key epoch on the same path: per-epoch sequence state starts over,
    // the send sequence keeps counting.
    void resetStreams() {
        ctrlReplay.reset();
        vidReplay.reset();
        rtx.reset();
        rrx.reset();
    }

    // Back to the unauthenticated state: keys dropped, sequences restarted.
    void reset() {
        keys = {};
        encrypted = false;
        seqTx = 0;
        resetStreams();
    }

    // Builds one control record around `payload` (header seq = seqTx++) into
    // `out`, encrypted when `encrypt` is set. Returns the record size, or 0
    // when it does not fit or encryption was requested before the keys exist.
    size_t sealControl(std::span<uint8_t> out, std::span<const uint8_t> payload, bool encrypt) {
        uint8_t record[kMaxDatagram + 64];
        ByteWriter w({record, sizeof(record)});
        write(w, PacketHeader{Channel::Control, 0, 0, seqTx++});
        w.putBytes(payload);
        if (!w.ok())
            return 0;
        if (!encrypt) {
            if (w.size() > out.size())
                return 0;
            std::memcpy(out.data(), record, w.size());
            return w.size();
        }
        if (!encrypted)
            return 0;
        return encryptDatagram(out, {record, w.size()}, keys.tx);
    }

    // Decrypts one record with the current rx key. Returns the plaintext size,
    // or 0 when authentication fails.
    size_t decrypt(std::span<uint8_t> plain, std::span<const uint8_t> record) const {
        return decryptDatagram(plain, record, keys.rx);
    }

    // Reads the header of a decrypted record and runs that channel's replay
    // filter. Returns the header when the record belongs to `expected` and is
    // not a replay; `r` is then positioned at the record body.
    std::optional<PacketHeader> acceptInner(ByteReader& r, Channel expected) {
        const PacketHeader h = readPacketHeader(r);
        if (!r.ok() || h.channel != expected)
            return std::nullopt;
        ReplayWindow& window = expected == Channel::Video ? vidReplay : ctrlReplay;
        if (!window.accept(h.seq))
            return std::nullopt;
        return h;
    }

    // Emits every due reliable fragment as a ReliableChunk payload through
    // send(span) -> bool. TCP paths pass retransmit = false (§ReliableTx).
    template <typename Send>
    void pumpReliable(uint64_t nowUs, int64_t rttUs, bool retransmit, Send&& send) {
        rtx.poll(
            nowUs, rttUs,
            [&](uint32_t id, uint16_t idx, uint16_t count, std::span<const uint8_t> payload) {
                uint8_t frag[1 + 4 + 2 + 2 + kReliableFragPayload];
                const size_t n = writeReliableChunk(frag, id, idx, count, payload);
                return n != 0 && send(std::span<const uint8_t>(frag, n));
            },
            retransmit);
    }

    // Feeds one received ReliableChunk. The ack payload (sent even for
    // duplicates of completed messages, so the sender can stop) goes out
    // through send(span); a completed message is returned, with its sender
    // message id in completedId when supplied.
    template <typename Send>
    std::optional<std::vector<uint8_t>> receiveChunk(ByteReader& reader, uint64_t nowUs, Send&& send,
                                                     uint32_t* completedId = nullptr) {
        const ReliableChunk chunk = readReliableChunk(reader);
        if (!reader.ok())
            return std::nullopt;
        auto message = rrx.onChunk(chunk.messageId, chunk.fragIndex, chunk.fragCount, chunk.payload, nowUs);
        uint8_t ack[32];
        const size_t n = writeReliableAck(ack, chunk.messageId, rrx.ackMask(chunk.messageId));
        if (n)
            send(std::span<const uint8_t>(ack, n));
        if (message && message->empty())
            message.reset();
        if (message && completedId)
            *completedId = chunk.messageId;
        return message;
    }

    std::optional<uint32_t> receiveAck(ByteReader& reader) {
        const uint32_t id = reader.get<uint32_t>();
        const uint64_t bitmap = reader.get<uint64_t>();
        return reader.ok() ? rtx.onAck(id, bitmap) : std::nullopt;
    }
};

}  // namespace remoteflash
