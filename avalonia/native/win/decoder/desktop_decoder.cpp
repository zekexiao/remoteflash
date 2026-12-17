#include "desktop_decoder.h"

#include <unknwn.h>

#include "decode_loop.h"

namespace remoteflash {

void DesktopDecoder::start(std::function<void()> onFrame) {
    stop();
    onFrame_ = std::move(onFrame);
    run_ = true;
    th_ = std::thread(&DesktopDecoder::loop, this);
}

void DesktopDecoder::stop() {
    if (!run_.exchange(false))
        return;
    if (th_.joinable())
        th_.join();
    if (auto* dev = static_cast<IUnknown*>(device_.exchange(nullptr)))
        dev->Release();
    frames.take();
}

void DesktopDecoder::setDevice(void* d3d11Device) {
    auto* unk = static_cast<IUnknown*>(d3d11Device);
    unk->AddRef();
    if (auto* old = static_cast<IUnknown*>(device_.exchange(d3d11Device)))
        old->Release();
    client_.requestKeyFrame();
}

void DesktopDecoder::loop() {
    VideoDecoder decoder;
    void* decoderDevice = nullptr;
    // Streams without a usable D3D11VA path (4:4:4) decode in software. A
    // short failure streak also switches over, so a hardware decoder that
    // opens but cannot decode the stream does not spin on key frames.
    // REMOTEFLASH_FORCE_SOFTWARE_DECODE=1 exercises the planar upload path on
    // hardware that does have a decoder.
    bool softwareOnly = forceSoftwareDecode();
    int failures = 0;
    int reportedHw = -1;
    int reportedCodec = -1;

    const auto prepare = [&](const CompleteFrame& in) {
        void* device = device_.load();
        if (!device)
            return false;  // renderer not up yet; the stream restarts on a key frame
        if (!decoder.ready() || decoder.codec() != in.codec || decoderDevice != device) {
            bool ok = in.type == FrameType::Key && decoder.init(in.codec, device, !softwareOnly);
            if (!ok && in.type == FrameType::Key && !softwareOnly) {
                softwareOnly = true;
                ok = decoder.init(in.codec, device, false);
            }
            if (!ok) {
                client_.requestKeyFrame();
                return false;
            }
            decoderDevice = device;
            failures = 0;
        }

        return true;
    };
    decodeLoop(client_, run_, frames, onFrame_, 50, prepare, [&](const CompleteFrame& in) {
        std::shared_ptr<DecodedFrame> out;
        if (!decoder.decode(in, out)) {
            decoder.close();
            client_.requestKeyFrame();
            if (!softwareOnly && ++failures >= 3)
                softwareOnly = true;
            return std::shared_ptr<DecodedFrame>{};
        }
        failures = 0;
        if (out) {
            const int hw = decoder.usedHardware() ? 1 : 0;
            const int codecVal = static_cast<int>(in.codec);
            if (hw != reportedHw || codecVal != reportedCodec) {
                reportedHw = hw;
                reportedCodec = codecVal;
                client_.setDecoderInfo(hw ? "D3D11VA" : "Software", codecDisplayName(in.codec));
            }
        }
        return out;
    });
}

}  // namespace remoteflash
