#include "media_backend.h"

#include <dxgi1_2.h>
#include <windows.h>
#include <wrl/client.h>

#include <string>

#include "d3d11_video_converter.h"
#include "dxgi_frame_source.h"
#include "ffmpeg_encoder.h"

namespace remoteflash::media {

namespace {

using Microsoft::WRL::ComPtr;

std::string narrowWide(const wchar_t* text) {
    if (!text || !*text)
        return {};
    const int need = WideCharToMultiByte(CP_UTF8, 0, text, -1, nullptr, 0, nullptr, nullptr);
    if (need <= 1)
        return {};
    std::string out(static_cast<size_t>(need - 1), '\0');
    WideCharToMultiByte(CP_UTF8, 0, text, -1, out.data(), need, nullptr, nullptr);
    return out;
}

}  // namespace

MediaBackend createMediaBackend() {
    return {std::make_unique<windows::DxgiFrameSource>(), std::make_unique<windows::D3d11VideoConverter>(),
            std::make_unique<windows::FfmpegEncoder>()};
}

EncoderCaps probeEncoderCaps(unsigned vendorId) {
    return windows::probeEncoderCaps(vendorId);
}

std::vector<MonitorInfo> enumerateMonitors() {
    std::vector<MonitorInfo> result;
    ComPtr<IDXGIFactory1> factory;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))))
        return result;
    // Mirror DxgiFrameSource::initialize: every enumerated output advances the
    // capture index, including detached outputs that cannot be listed.
    int index = 0;
    for (UINT a = 0;; ++a) {
        ComPtr<IDXGIAdapter1> adapter;
        const HRESULT adapterHr = factory->EnumAdapters1(a, &adapter);
        if (adapterHr == DXGI_ERROR_NOT_FOUND)
            break;
        if (FAILED(adapterHr))
            break;
        DXGI_ADAPTER_DESC1 adapterDesc{};
        adapter->GetDesc1(&adapterDesc);
        const std::string adapterName = narrowWide(adapterDesc.Description);
        for (UINT o = 0;; ++o) {
            ComPtr<IDXGIOutput> output;
            const HRESULT outputHr = adapter->EnumOutputs(o, &output);
            if (outputHr == DXGI_ERROR_NOT_FOUND)
                break;
            if (FAILED(outputHr))
                break;
            const int currentIndex = index++;
            DXGI_OUTPUT_DESC desc{};
            if (FAILED(output->GetDesc(&desc)) || !desc.DeviceName[0] || !desc.AttachedToDesktop)
                continue;
            const RECT& rect = desc.DesktopCoordinates;
            const int width = static_cast<int>(rect.right - rect.left);
            const int height = static_cast<int>(rect.bottom - rect.top);
            if (width <= 0 || height <= 0 || width > 65535 || height > 65535)
                continue;
            MonitorInfo info;
            info.index = currentIndex;
            info.bounds = {rect.left, rect.top, rect.right, rect.bottom};
            info.width = width;
            info.height = height;
            info.name = narrowWide(desc.DeviceName);
            if (!adapterName.empty())
                info.name += " (" + adapterName + ")";
            DISPLAY_DEVICEW monitor{sizeof(monitor)};
            if (EnumDisplayDevicesW(desc.DeviceName, 0, &monitor, EDD_GET_DEVICE_INTERFACE_NAME))
                info.monitorId = monitor.DeviceID;
            MONITORINFO mi{};
            mi.cbSize = sizeof(mi);
            info.primary = GetMonitorInfoW(desc.Monitor, &mi) && (mi.dwFlags & MONITORINFOF_PRIMARY) != 0;
            result.push_back(std::move(info));
            if (result.size() >= kMonitorMaxCount)
                return result;
        }
    }
    return result;
}

}  // namespace remoteflash::media
