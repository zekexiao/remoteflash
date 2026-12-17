#include "dxgi_frame_source.h"

#include <d3d10.h>
#include <winrt/Windows.Foundation.h>
#include <winrt/Windows.Graphics.Capture.h>
#include <winrt/Windows.Graphics.DirectX.Direct3D11.h>
#include <windows.graphics.capture.interop.h>
#include <windows.graphics.directx.direct3d11.interop.h>

#include <algorithm>
#include <cstdio>
#include <vector>
#include "remoteflash/log.h"

using Microsoft::WRL::ComPtr;

namespace remoteflash::media::windows {

namespace capture = winrt::Windows::Graphics::Capture;
namespace directx = winrt::Windows::Graphics::DirectX;

struct DxgiFrameSource::WgcCapture {
    capture::Direct3D11CaptureFramePool pool{nullptr};
    capture::GraphicsCaptureSession session{nullptr};
    capture::Direct3D11CaptureFrame held{nullptr};
    std::shared_ptr<winrt::handle> ready =
        std::make_shared<winrt::handle>(CreateEventW(nullptr, FALSE, FALSE, nullptr));

    ~WgcCapture() {
        try {
            if (session)
                session.Close();
            if (pool)
                pool.Close();
        } catch (const winrt::hresult_error&) {
        }
    }

    void start(HMONITOR monitor, IDXGIDevice* device, CaptureFormat& format) {
        winrt::check_bool(static_cast<bool>(*ready));
        auto factory = winrt::get_activation_factory<capture::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
        capture::GraphicsCaptureItem item{nullptr};
        winrt::check_hresult(
            factory->CreateForMonitor(monitor, winrt::guid_of<capture::IGraphicsCaptureItem>(), winrt::put_abi(item)));
        directx::Direct3D11::IDirect3DDevice projected{nullptr};
        winrt::check_hresult(
            CreateDirect3D11DeviceFromDXGIDevice(device, reinterpret_cast<IInspectable**>(winrt::put_abi(projected))));
        const auto size = item.Size();
        pool = capture::Direct3D11CaptureFramePool::CreateFreeThreaded(
            projected, directx::DirectXPixelFormat::B8G8R8A8UIntNormalized, 2, size);
        pool.FrameArrived([signal = ready](auto const&, auto const&) { SetEvent(signal->get()); });
        session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled(false);
        session.StartCapture();
        format.width = size.Width;
        format.height = size.Height;
    }

    CaptureStatus acquire(int timeoutMs, const CaptureFormat& format, FramePtr& frame) {
        auto next = pool.TryGetNextFrame();
        if (!next) {
            WaitForSingleObject(ready->get(), timeoutMs);
            next = pool.TryGetNextFrame();
        }
        if (!next)
            return CaptureStatus::Timeout;
        held = std::move(next);
        const auto size = held.ContentSize();
        if (size.Width != format.width || size.Height != format.height)
            return CaptureStatus::DeviceLost;
        auto access = held.Surface().as<::Windows::Graphics::DirectX::Direct3D11::IDirect3DDxgiInterfaceAccess>();
        ComPtr<ID3D11Texture2D> texture;
        winrt::check_hresult(access->GetInterface(IID_PPV_ARGS(&texture)));
        frame = std::make_unique<D3d11Frame>(std::move(texture));
        return CaptureStatus::Captured;
    }
};

DxgiFrameSource::DxgiFrameSource() = default;
DxgiFrameSource::~DxgiFrameSource() = default;

static std::string narrow(const wchar_t* w) {
    char buf[256] = {};
    WideCharToMultiByte(CP_UTF8, 0, w, -1, buf, sizeof(buf) - 1, nullptr, nullptr);
    return buf;
}

bool DxgiFrameSource::initialize(const CaptureOptions& options) {
    wchar_t backend[16]{};
    preferWgc_ = GetEnvironmentVariableW(L"REMOTEFLASH_CAPTURE", backend, ARRAYSIZE(backend)) == 3 &&
                 _wcsicmp(backend, L"wgc") == 0;
    ComPtr<IDXGIFactory1> factory;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))))
        return false;

    ComPtr<IDXGIAdapter1> adapter;
    ComPtr<IDXGIOutput> output;
    int index = 0;
    bool found = false;
    for (UINT a = 0; !found && factory->EnumAdapters1(a, &adapter) != DXGI_ERROR_NOT_FOUND; ++a) {
        for (UINT o = 0; adapter->EnumOutputs(o, &output) != DXGI_ERROR_NOT_FOUND; ++o) {
            if (index++ == options.monitorIndex) {
                found = true;
                break;
            }
        }
    }
    if (!found) {
        remoteflash::log::error("capture: monitor %d not found (%d available)\n", options.monitorIndex, index);
        return false;
    }

    DXGI_ADAPTER_DESC1 ad{};
    adapter->GetDesc1(&ad);
    DXGI_OUTPUT_DESC od{};
    if (FAILED(output->GetDesc(&od)))
        return false;
    DISPLAY_DEVICEW monitor{sizeof(monitor)};
    if (EnumDisplayDevicesW(od.DeviceName, 0, &monitor, EDD_GET_DEVICE_INTERFACE_NAME))
        format_.monitorId = monitor.DeviceID;
    format_.bounds = {od.DesktopCoordinates.left, od.DesktopCoordinates.top, od.DesktopCoordinates.right,
                      od.DesktopCoordinates.bottom};
    format_.width = od.DesktopCoordinates.right - od.DesktopCoordinates.left;
    format_.height = od.DesktopCoordinates.bottom - od.DesktopCoordinates.top;
    // Learn the refresh rate before any duplication object exists: the
    // capture thread may not be attached to the input desktop yet (lock
    // screen, service start), and DuplicateOutput would fail there. Pick the
    // highest mode that matches the current desktop size.
    UINT modeCount = 0;
    if (SUCCEEDED(output->GetDisplayModeList(DXGI_FORMAT_B8G8R8A8_UNORM, 0, &modeCount, nullptr)) && modeCount) {
        std::vector<DXGI_MODE_DESC> modes(modeCount);
        if (SUCCEEDED(output->GetDisplayModeList(DXGI_FORMAT_B8G8R8A8_UNORM, 0, &modeCount, modes.data()))) {
            for (const auto& mode : modes) {
                if (static_cast<int>(mode.Width) != format_.width || static_cast<int>(mode.Height) != format_.height ||
                    mode.RefreshRate.Denominator == 0)
                    continue;
                const int hz = static_cast<int>(
                    (static_cast<uint64_t>(mode.RefreshRate.Numerator) + mode.RefreshRate.Denominator / 2) /
                    mode.RefreshRate.Denominator);
                format_.refreshHz = std::max(format_.refreshHz, hz);
            }
        }
    }
    format_.vendorId = ad.VendorId;
    format_.monitorIndex = options.monitorIndex;
    format_.monitorName = narrow(od.DeviceName);
    format_.description = narrow(od.DeviceName) + " on " + narrow(ad.Description);

    const D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0};
    const HRESULT hr = D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr,
                                         D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT, levels,
                                         ARRAYSIZE(levels), D3D11_SDK_VERSION, &device_, nullptr, &context_);
    if (FAILED(hr)) {
        remoteflash::log::error("capture: D3D11CreateDevice failed 0x%08lx\n", static_cast<unsigned long>(hr));
        return false;
    }
    // The encoder uses this device from inside FFmpeg/the vendor runtime.
    ComPtr<ID3D10Multithread> mt;
    if (SUCCEEDED(context_.As(&mt)))
        mt->SetMultithreadProtected(TRUE);

    return SUCCEEDED(output.As(&output_));
}

bool DxgiFrameSource::restart() {
    release();
    wgc_.reset();
    dup_.Reset();
    if (!format_.monitorId.empty()) {
        DXGI_OUTPUT_DESC output{};
        DISPLAY_DEVICEW device{sizeof(device)};
        if (FAILED(output_->GetDesc(&output)) || !output.AttachedToDesktop ||
            !EnumDisplayDevicesW(output.DeviceName, 0, &device, EDD_GET_DEVICE_INTERFACE_NAME) ||
            _wcsicmp(format_.monitorId.c_str(), device.DeviceID) != 0)
            return false;
        const auto& rect = output.DesktopCoordinates;
        format_.bounds = {rect.left, rect.top, rect.right, rect.bottom};
    }
    format_.refreshHz = 0;  // WGC does not expose the mode; Dup sets it below
    if (preferWgc_) {
        try {
            // Keep WinRT initialized for the lifetime of the capture thread.
            struct Apartment {
                HRESULT result = RoInitialize(RO_INIT_MULTITHREADED);
                ~Apartment() {
                    if (SUCCEEDED(result))
                        RoUninitialize();
                }
            };
            static thread_local Apartment apartment;
            if (apartment.result != RPC_E_CHANGED_MODE)
                winrt::check_hresult(apartment.result);
            DXGI_OUTPUT_DESC desc{};
            winrt::check_hresult(output_->GetDesc(&desc));
            ComPtr<IDXGIDevice> dxgi;
            winrt::check_hresult(device_.As(&dxgi));
            auto capture = std::make_unique<WgcCapture>();
            capture->start(desc.Monitor, dxgi.Get(), format_);
            wgc_ = std::move(capture);
            remoteflash::log::info("capture: Windows Graphics Capture active\n");
            return true;
        } catch (const winrt::hresult_error& e) {
            remoteflash::log::warn("capture: WGC failed 0x%08lx, using Desktop Duplication\n",
                                   static_cast<unsigned long>(e.code().value));
        }
    }
    if (FAILED(output_->DuplicateOutput(device_.Get(), &dup_)))
        return false;
    DXGI_OUTDUPL_DESC d{};
    dup_->GetDesc(&d);
    format_.width = static_cast<int>(d.ModeDesc.Width);
    format_.height = static_cast<int>(d.ModeDesc.Height);
    format_.refreshHz = d.ModeDesc.RefreshRate.Denominator
                            ? static_cast<int>((static_cast<uint64_t>(d.ModeDesc.RefreshRate.Numerator) +
                                                d.ModeDesc.RefreshRate.Denominator / 2) /
                                               d.ModeDesc.RefreshRate.Denominator)
                            : 0;
    return true;
}

CaptureStatus DxgiFrameSource::acquire(int timeoutMs, FramePtr& frame) {
    damageRects_.clear();
    if (wgc_) {
        release();
        try {
            return wgc_->acquire(timeoutMs, format_, frame);
        } catch (const winrt::hresult_error&) {
            return CaptureStatus::DeviceLost;
        }
    }
    if (!dup_)
        return CaptureStatus::DeviceLost;
    release();
    DXGI_OUTDUPL_FRAME_INFO info{};
    ComPtr<IDXGIResource> res;
    const HRESULT hr = dup_->AcquireNextFrame(static_cast<UINT>(timeoutMs), &info, &res);
    if (hr == DXGI_ERROR_WAIT_TIMEOUT)
        return CaptureStatus::Timeout;
    if (FAILED(hr)) {
        // Mode change, desktop switch (UAC, lock screen), or driver reset.
        dup_.Reset();
        return CaptureStatus::DeviceLost;
    }
    held_ = true;
    // LastPresentTime == 0 means only the pointer moved; the image is unchanged.
    if (info.LastPresentTime.QuadPart == 0) {
        release();
        return CaptureStatus::Timeout;
    }
    ComPtr<ID3D11Texture2D> texture;
    if (FAILED(res.As(&texture))) {
        release();
        return CaptureStatus::Error;
    }
    if (trackDamage_ && info.TotalMetadataBufferSize)
        readDamage(info.TotalMetadataBufferSize);
    frame = std::make_unique<D3d11Frame>(std::move(texture));
    return CaptureStatus::Captured;
}

void DxgiFrameSource::readDamage(UINT metadataSize) {
    constexpr UINT maxBytes = kMaxDamageRects * sizeof(DXGI_OUTDUPL_MOVE_RECT);
    if (metadataSize > maxBytes) {
        damageRects_.push_back({0, 0, format_.width, format_.height});
        return;
    }
    const auto append = [&](const RECT& rect) {
        damageRects_.push_back({static_cast<int>(rect.left), static_cast<int>(rect.top), static_cast<int>(rect.right),
                                static_cast<int>(rect.bottom)});
    };
    moveRects_.resize((metadataSize + sizeof(DXGI_OUTDUPL_MOVE_RECT) - 1) / sizeof(DXGI_OUTDUPL_MOVE_RECT));
    dirtyRects_.resize((metadataSize + sizeof(RECT) - 1) / sizeof(RECT));
    UINT bytes = 0;
    if (SUCCEEDED(dup_->GetFrameMoveRects(metadataSize, moveRects_.data(), &bytes))) {
        for (UINT i = 0; i < bytes / sizeof(DXGI_OUTDUPL_MOVE_RECT); ++i)
            append(moveRects_[i].DestinationRect);
    }
    if (SUCCEEDED(dup_->GetFrameDirtyRects(metadataSize, dirtyRects_.data(), &bytes))) {
        for (UINT i = 0; i < bytes / sizeof(RECT); ++i)
            append(dirtyRects_[i]);
    }
}

void DxgiFrameSource::release() noexcept {
    if (wgc_)
        wgc_->held = nullptr;
    if (held_ && dup_)
        dup_->ReleaseFrame();
    held_ = false;
}

}  // namespace remoteflash::media::windows
