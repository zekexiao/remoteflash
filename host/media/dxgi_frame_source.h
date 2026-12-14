#pragma once

#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>

#include <memory>
#include <string>
#include <vector>

#include "media.h"

namespace remoteflash::media::windows {

class D3d11Frame final : public Frame {
public:
    explicit D3d11Frame(Microsoft::WRL::ComPtr<ID3D11Texture2D> texture) : texture_(std::move(texture)) {}
    void* nativeHandle() noexcept override { return texture_.Get(); }

private:
    Microsoft::WRL::ComPtr<ID3D11Texture2D> texture_;
};

// GPU capture of one monitor via Desktop Duplication or Windows Graphics Capture.
class DxgiFrameSource final : public FrameSource {
public:
    DxgiFrameSource();
    ~DxgiFrameSource() override;
    bool initialize(const CaptureOptions& options) override;
    bool restart() override;
    const CaptureFormat& format() const noexcept override { return format_; }
    std::string captureMethod() const override { return wgc_ ? "WGC" : "DXGI"; }
    bool setDamageTracking(bool enabled) override { return trackDamage_ = enabled && dup_.Get() != nullptr; }
    std::span<const DamageRect> damageRects() const override { return damageRects_; }
    CaptureStatus acquire(int timeoutMs, FramePtr& frame) override;
    void release() noexcept override;

    ID3D11Device* device() const { return device_.Get(); }
    ID3D11DeviceContext* context() const { return context_.Get(); }

private:
    void readDamage(UINT metadataSize);
    struct WgcCapture;
    std::unique_ptr<WgcCapture> wgc_;
    bool preferWgc_ = false;
    Microsoft::WRL::ComPtr<ID3D11Device> device_;
    Microsoft::WRL::ComPtr<ID3D11DeviceContext> context_;
    Microsoft::WRL::ComPtr<IDXGIOutput1> output_;
    Microsoft::WRL::ComPtr<IDXGIOutputDuplication> dup_;
    CaptureFormat format_;
    bool held_ = false;
    bool trackDamage_ = false;
    std::vector<DamageRect> damageRects_;
    std::vector<RECT> dirtyRects_;
    std::vector<DXGI_OUTDUPL_MOVE_RECT> moveRects_;
};

}  // namespace remoteflash::media::windows
