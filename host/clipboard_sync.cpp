#include "clipboard_worker.h"

#include <windows.h>
#include <wincodec.h>
#include <wrl/client.h>

#include <cstring>
#include <optional>
#include <vector>

#include "remoteflash/clipboard_transfer.h"
#include "remoteflash/win_file_clipboard.h"
#include "remoteflash/log.h"
#include "shared_state.h"
#include "utf8_conv.h"

namespace {

using namespace remoteflash;
using Microsoft::WRL::ComPtr;

class WindowsClipboard {
public:
    ~WindowsClipboard() {
        winClipboardReleaseOwnedFiles();
        if (window_)
            DestroyWindow(window_);
        factory_.Reset();
        if (comInitialized_)
            CoUninitialize();
    }

    bool open() {
        comInitialized_ = SUCCEEDED(CoInitializeEx(nullptr, COINIT_MULTITHREADED));
        if (comInitialized_)
            CoCreateInstance(CLSID_WICImagingFactory, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&factory_));
        png_ = RegisterClipboardFormatW(L"PNG");
        window_ = CreateWindowExW(0, L"STATIC", nullptr, 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, nullptr, nullptr);
        return window_ != nullptr;
    }

    bool write(uint8_t mode, const std::string& data,
               const std::shared_ptr<ClipFileContentSource>& source = {}) {
        if (mode == static_cast<uint8_t>(ClipMode::Files)) {
            std::vector<ClipFileDesc> descriptors;
            if (!source || !parseClipFileList(
                               {reinterpret_cast<const uint8_t*>(data.data()), data.size()}, descriptors))
                return false;
            std::string error;
            if (!winClipboardPublishFiles(descriptors, source, error)) {
                log::warn("clipboard: cannot publish files (%s)\n", error.c_str());
                return false;
            }
            return true;
        }
        winClipboardReleaseOwnedFiles();
        if (mode == static_cast<uint8_t>(ClipMode::Html)) {
            std::string plain;
            std::string html;
            if (!parseClipHtmlPayload({reinterpret_cast<const uint8_t*>(data.data()), data.size()}, plain, html))
                return false;
            std::string error;
            if (!winClipboardWriteHtml(plain, html, error)) {
                log::warn("clipboard: cannot write HTML (%s)\n", error.c_str());
                return false;
            }
            return true;
        }
        if (mode == static_cast<uint8_t>(ClipMode::Text)) {
            const auto wide = utf8ToWide(data);
            if (!openClipboard())
                return false;
            const bool ok = EmptyClipboard() && put(CF_UNICODETEXT, wide.c_str(), (wide.size() + 1) * sizeof(wchar_t));
            CloseClipboard();
            return ok;
        }
        if (mode != static_cast<uint8_t>(ClipMode::Png) || !isClipboardPng(data))
            return false;
        auto dib = decodePng(data);
        if (dib.empty() || !openClipboard())
            return false;
        bool ok = false;
        if (EmptyClipboard()) {
            ok = put(CF_DIBV5, dib.data(), dib.size());
            if (png_)
                ok = put(png_, data.data(), data.size()) || ok;
        }
        CloseClipboard();
        return ok;
    }

    bool clear() {
        winClipboardReleaseOwnedFiles();
        if (!openClipboard())
            return false;
        const bool ok = EmptyClipboard() != FALSE;
        CloseClipboard();
        return ok;
    }

    void clearRemoteFiles() { winClipboardClearFilesIfOwned(); }

    void remoteHandled() { lastSeq_ = GetClipboardSequenceNumber(); }

    std::optional<LocalClip> pollLocalChange() {
        const DWORD seq = GetClipboardSequenceNumber();
        if (seq == lastSeq_ || !openClipboard())
            return std::nullopt;
        lastSeq_ = seq;
        // An Explorer file/folder copy has CF_HDROP. It takes priority over
        // text/image formats some shell extensions attach alongside it.
        if (HANDLE drop = IsClipboardFormatAvailable(CF_HDROP) ? GetClipboardData(CF_HDROP) : nullptr) {
            WinClipboardFileSnapshot snapshot;
            std::string error;
            const bool ok = winClipboardParseFileDrop(drop, snapshot, error);
            CloseClipboard();
            if (!ok) {
                log::warn("clipboard: file copy unsupported (%s)\n", error.c_str());
                return LocalClip{};
            }
            std::vector<uint8_t> encoded(kClipTextMaxBytes);
            const size_t n = buildClipFileList(encoded, snapshot.descriptors);
            if (!n) {
                log::warn("clipboard: file copy exceeds the clipboard list limits\n");
                return LocalClip{};
            }
            LocalClip out;
            out.mode = static_cast<uint8_t>(ClipMode::Files);
            out.data.assign(reinterpret_cast<const char*>(encoded.data()), n);
            out.files = std::move(snapshot.descriptors);
            out.filePaths = std::move(snapshot.paths);
            return out;
        }
        auto text = copy(CF_UNICODETEXT, kClipTextMaxBytes * sizeof(wchar_t));
        const bool unreadableText = text.empty() && IsClipboardFormatAvailable(CF_UNICODETEXT);
        auto png = text.empty() && png_ ? copy(png_, kClipPngMaxBytes) : std::string();
        const bool image = (png_ && IsClipboardFormatAvailable(png_)) || IsClipboardFormatAvailable(CF_DIBV5) ||
                           IsClipboardFormatAvailable(CF_DIB);
        std::string dib;
        if (text.empty() && !isClipboardPng(png) && image) {
            dib = copy(CF_DIBV5, kDibMaxBytes);
            if (dib.empty())
                dib = copy(CF_DIB, kDibMaxBytes);
        }
        CloseClipboard();
        if (text.size() >= sizeof(wchar_t) && text.size() % sizeof(wchar_t) == 0) {
            std::wstring wide(text.size() / sizeof(wchar_t), L'\0');
            std::memcpy(wide.data(), text.data(), text.size());
            wide.back() = L'\0';
            if (!wide.empty() && wide.front()) {
                LocalClip out;
                out.mode = static_cast<uint8_t>(ClipMode::Text);
                out.data = wideToUtf8(wide.c_str());
                std::string htmlPlain;
                std::string html;
                if (winClipboardReadLocalHtml(htmlPlain, html) && !html.empty()) {
                    // Prefer the clipboard's Unicode text as fallback so both
                    // parts agree on the plain representation.
                    if (!htmlPlain.empty() && htmlPlain != out.data)
                        out.data = std::move(htmlPlain);
                    out.html = std::move(html);
                }
                return out;
            }
        }
        if (!dib.empty())
            png = encodeDib(dib);
        if (isClipboardPng(png))
            return LocalClip{static_cast<uint8_t>(ClipMode::Png), std::move(png)};
        return image || unreadableText ? LocalClip{} : LocalClip{static_cast<uint8_t>(ClipMode::Clear), {}};
    }

    void finishPoll() {
        MSG msg;
        while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE))
            DispatchMessageW(&msg);
        Sleep(250);
    }

private:
    static constexpr uint64_t kMaxPixels = 64 * 1024 * 1024;
    static constexpr size_t kDibMaxBytes = 4 * kMaxPixels + sizeof(BITMAPV5HEADER) + 1024;

    bool openClipboard() const {
        for (int attempt = 0; attempt < 4; ++attempt) {
            if (OpenClipboard(window_))
                return true;
            Sleep(50);
        }
        return false;
    }

    static std::string copy(UINT format, size_t cap) {
        HANDLE mem = GetClipboardData(format);
        if (!mem)
            return {};
        const auto size = GlobalSize(mem);
        if (size > cap) {
            log::warn("clipboard: Windows clipboard format %u exceeds the size limit\n", format);
            return {};
        }
        const auto* data = static_cast<const char*>(GlobalLock(mem));
        if (!data)
            return {};
        std::string out(data, size);
        GlobalUnlock(mem);
        return out;
    }

    static bool put(UINT format, const void* data, size_t size) {
        HGLOBAL mem = GlobalAlloc(GMEM_MOVEABLE, size);
        if (!mem)
            return false;
        if (void* dst = GlobalLock(mem)) {
            std::memcpy(dst, data, size);
            GlobalUnlock(mem);
            if (SetClipboardData(format, mem))
                return true;
        }
        GlobalFree(mem);
        return false;
    }

    ComPtr<IWICBitmapFrameDecode> decode(const void* data, size_t size) const {
        ComPtr<IWICStream> stream;
        ComPtr<IWICBitmapDecoder> decoder;
        ComPtr<IWICBitmapFrameDecode> frame;
        if (factory_ && SUCCEEDED(factory_->CreateStream(&stream)) &&
            SUCCEEDED(stream->InitializeFromMemory(const_cast<BYTE*>(static_cast<const BYTE*>(data)),
                                                   static_cast<DWORD>(size))) &&
            SUCCEEDED(factory_->CreateDecoderFromStream(stream.Get(), nullptr, WICDecodeMetadataCacheOnLoad, &decoder)))
            decoder->GetFrame(0, &frame);
        return frame;
    }

    std::vector<BYTE> decodePng(const std::string& png) const {
        auto frame = decode(png.data(), png.size());
        UINT width = 0, height = 0;
        ComPtr<IWICFormatConverter> converter;
        if (!frame || FAILED(frame->GetSize(&width, &height)) || !width || !height ||
            uint64_t{width} * height > kMaxPixels || FAILED(factory_->CreateFormatConverter(&converter)) ||
            FAILED(converter->Initialize(frame.Get(), GUID_WICPixelFormat32bppBGRA, WICBitmapDitherTypeNone, nullptr, 0,
                                         WICBitmapPaletteTypeCustom)))
            return {};
        BITMAPV5HEADER header{};
        header.bV5Size = sizeof(header);
        header.bV5Width = static_cast<LONG>(width);
        header.bV5Height = -static_cast<LONG>(height);
        header.bV5Planes = 1;
        header.bV5BitCount = 32;
        header.bV5Compression = BI_BITFIELDS;
        header.bV5SizeImage = width * height * 4;
        header.bV5RedMask = 0x00ff0000;
        header.bV5GreenMask = 0x0000ff00;
        header.bV5BlueMask = 0x000000ff;
        header.bV5AlphaMask = 0xff000000;
        header.bV5CSType = LCS_sRGB;
        std::vector<BYTE> dib(sizeof(header) + header.bV5SizeImage);
        std::memcpy(dib.data(), &header, sizeof(header));
        if (FAILED(converter->CopyPixels(nullptr, width * 4, header.bV5SizeImage, dib.data() + sizeof(header))))
            return {};
        return dib;
    }

    std::string encodeDib(const std::string& dib) const {
        BITMAPINFOHEADER info{};
        if (dib.size() < sizeof(info))
            return {};
        std::memcpy(&info, dib.data(), sizeof(info));
        if (info.biSize < sizeof(info) || info.biSize > dib.size() || info.biWidth <= 0 || !info.biHeight ||
            uint64_t{static_cast<uint32_t>(info.biWidth)} * std::abs(int64_t{info.biHeight}) > kMaxPixels)
            return {};
        const size_t palette = info.biClrUsed ? info.biClrUsed : (info.biBitCount <= 8 ? 1u << info.biBitCount : 0);
        const size_t masks = info.biSize == sizeof(info) && info.biCompression == BI_BITFIELDS ? 12 : 0;
        const size_t offset = info.biSize + masks + palette * sizeof(RGBQUAD);
        if (offset >= dib.size())
            return {};
        BITMAPFILEHEADER bmpHeader{};
        bmpHeader.bfType = 0x4d42;
        bmpHeader.bfSize = static_cast<DWORD>(sizeof(bmpHeader) + dib.size());
        bmpHeader.bfOffBits = static_cast<DWORD>(sizeof(bmpHeader) + offset);
        std::vector<BYTE> bmp(bmpHeader.bfSize);
        std::memcpy(bmp.data(), &bmpHeader, sizeof(bmpHeader));
        std::memcpy(bmp.data() + sizeof(bmpHeader), dib.data(), dib.size());
        auto source = decode(bmp.data(), bmp.size());
        ComPtr<IStream> stream;
        ComPtr<IWICBitmapEncoder> encoder;
        ComPtr<IWICBitmapFrameEncode> dest;
        if (!source || FAILED(CreateStreamOnHGlobal(nullptr, TRUE, &stream)) ||
            FAILED(factory_->CreateEncoder(GUID_ContainerFormatPng, nullptr, &encoder)) ||
            FAILED(encoder->Initialize(stream.Get(), WICBitmapEncoderNoCache)) ||
            FAILED(encoder->CreateNewFrame(&dest, nullptr)) || FAILED(dest->Initialize(nullptr)) ||
            FAILED(dest->WriteSource(source.Get(), nullptr)) || FAILED(dest->Commit()) || FAILED(encoder->Commit()))
            return {};
        STATSTG stat{};
        HGLOBAL mem{};
        if (FAILED(stream->Stat(&stat, STATFLAG_NONAME)) || FAILED(GetHGlobalFromStream(stream.Get(), &mem)))
            return {};
        if (stat.cbSize.QuadPart > kClipPngMaxBytes) {
            log::warn("clipboard: PNG exceeds the 16 MiB transfer limit\n");
            return {};
        }
        const auto* bytes = static_cast<const char*>(GlobalLock(mem));
        if (!bytes)
            return {};
        std::string png(bytes, static_cast<size_t>(stat.cbSize.QuadPart));
        GlobalUnlock(mem);
        return png;
    }

    DWORD lastSeq_ = GetClipboardSequenceNumber();
    HWND window_ = nullptr;
    UINT png_ = 0;
    bool comInitialized_ = false;
    ComPtr<IWICImagingFactory> factory_;
};

}  // namespace

void clipboardThread(ClipboardState& clip) {
    WindowsClipboard board;
    if (board.open())
        runClipboardWorker(clip, board, g_shared.run, 16);
}
