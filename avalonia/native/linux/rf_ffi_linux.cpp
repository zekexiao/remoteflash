// FFmpeg decodes into an X11 presenter bound to a child window created by
// rf_x11_create_video_window for Avalonia's NativeControlHost.

#include <X11/Xlib.h>
// X.h defines CursorShape as a plain macro, which collides with the protocol enum.
#undef CursorShape

#include <algorithm>
#include <memory>
#include <mutex>

#include "linux_decoder.h"
#include "remoteflash/clock.h"
#include "remoteflash/rf_ffi.h"
#include "rf_ffi_session.h"
#include "x11_keyboard.h"
#include "x11_video_renderer.h"

namespace {

struct LinuxSession final : FfiSession {
    std::unique_ptr<remoteflash::LinuxDecoder> decoder;
    std::unique_ptr<remoteflash::X11VideoRenderer> renderer;
    X11KeyboardGrab keyboard;
    bool keyboardStarted = false;
    unsigned long window = 0;
    std::atomic<bool> showRemoteCursor{false};

    LinuxSession() : decoder(std::make_unique<remoteflash::LinuxDecoder>(client)) {}

    ~LinuxSession() override {
        std::lock_guard lock(lifecycleMutex);
        started = false;
        keyboard.stop();
        decoder->stop();
        client.stop();
        renderer.reset();
    }

    void startDecoder() {
        if (!started || !renderer)
            return;
        decoder->start(
            [this] {
                auto frame = decoder->frames.take();
                if (!frame)
                    return;
                const uint64_t captureTsUs = (*frame)->captureTsUs;
                if (!renderer || !renderer->render(std::move(*frame), cursor()))
                    return;
                ++client.stats.framesRendered;
                const int64_t latency =
                    static_cast<int64_t>(remoteflash::nowUs()) - static_cast<int64_t>(client.toLocalUs(captureTsUs));
                client.stats.renderLatencyUs += static_cast<uint64_t>(std::max<int64_t>(latency, 0));
            },
            [this] {
                if (renderer)
                    renderer->refresh(cursor());
            });
    }

    remoteflash::RemoteCursor cursor() const {
        if (!showRemoteCursor.load())
            return {};
        remoteflash::RemoteCursor c;
        c.visible = client.stats.cursorVisible.load();
        c.x = client.stats.cursorX.load() / 65535.0;
        c.y = client.stats.cursorY.load() / 65535.0;
        c.shape = static_cast<int>(client.stats.cursorShape.load());
        return c;
    }

    void setRemoteCursorVisible(bool visible) override { showRemoteCursor.store(visible); }

    void onStarted() override {
        if (!keyboardStarted)
            keyboardStarted = keyboard.start(&client);
        startDecoder();
    }

    void onStopping() override {
        keyboard.setEnabled(false);
        decoder->stop();
    }

    void setKeyboardCapture(bool enabled) override {
        if (keyboardStarted)
            keyboard.setEnabled(enabled);
    }

    void setVideoWindow(void* handle) override {
        const auto xid = static_cast<unsigned long>(reinterpret_cast<uintptr_t>(handle));
        std::lock_guard lock(lifecycleMutex);
        decoder->stop();
        renderer.reset();
        window = xid;
        keyboard.setWindow(xid);
        if (!xid)
            return;
        auto fresh = std::make_unique<remoteflash::X11VideoRenderer>();
        if (!fresh->attach(xid))
            return;
        renderer = std::move(fresh);
        startDecoder();
    }
};

// Video windows are created on a process-wide connection that stays open:
// X destroys a client's windows when its connection closes. windowMutex
// keeps it single-threaded.
std::mutex windowMutex;
Display* windowDisplay() {
    static Display* dpy = XOpenDisplay(nullptr);
    return dpy;
}

}  // namespace

FfiSessionOwner makeFfiSession() {
    return std::make_unique<LinuxSession>();
}

extern "C" {

RF_API unsigned long rf_x11_create_video_window(unsigned long parent) {
    std::lock_guard lock(windowMutex);
    Display* dpy = windowDisplay();
    if (!dpy || !parent)
        return 0;
    // InputOutput child with the parent's visual. No input mask is selected,
    // so pointer events propagate to Avalonia's window underneath.
    const Window w = XCreateSimpleWindow(dpy, parent, 0, 0, 1, 1, 0, 0, BlackPixel(dpy, DefaultScreen(dpy)));
    XSetWindowAttributes attrs{};
    attrs.do_not_propagate_mask = 0;
    attrs.background_pixel = BlackPixel(dpy, DefaultScreen(dpy));
    XChangeWindowAttributes(dpy, w, CWDontPropagate | CWBackPixel, &attrs);
    XMapWindow(dpy, w);
    XSync(dpy, False);
    return w;
}

RF_API void rf_x11_destroy_video_window(unsigned long window) {
    std::lock_guard lock(windowMutex);
    if (Display* dpy = windowDisplay(); dpy && window) {
        XDestroyWindow(dpy, window);
        XSync(dpy, False);
    }
}

RF_API void rf_x11_move_resize_video_window(unsigned long window, int x, int y, int width, int height) {
    std::lock_guard lock(windowMutex);
    if (Display* dpy = windowDisplay(); dpy && window && width > 0 && height > 0) {
        XMoveResizeWindow(dpy, window, x, y, static_cast<unsigned>(width), static_cast<unsigned>(height));
        XFlush(dpy);
    }
}

RF_API void rf_x11_activate_window(unsigned long window) {
    std::lock_guard lock(windowMutex);
    Display* dpy = windowDisplay();
    if (!dpy || !window)
        return;
    XEvent ev{};
    ev.xclient.type = ClientMessage;
    ev.xclient.window = window;
    ev.xclient.message_type = XInternAtom(dpy, "_NET_ACTIVE_WINDOW", False);
    ev.xclient.format = 32;
    ev.xclient.data.l[0] = 2;  // source indication: pager / user request
    ev.xclient.data.l[1] = CurrentTime;
    XSendEvent(dpy, DefaultRootWindow(dpy), False, SubstructureRedirectMask | SubstructureNotifyMask, &ev);
    XFlush(dpy);
}

}  // extern "C"
