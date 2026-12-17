#include <X11/Xatom.h>
#include <X11/Xlib.h>
#include <X11/extensions/Xfixes.h>
// X.h defines CursorShape as a plain macro, which collides with the protocol enum.
#undef CursorShape
#include <poll.h>

#include <optional>
#include <string>

#include "clipboard_worker.h"
#include "remoteflash/clock.h"
#include "remoteflash/clipboard_transfer.h"
#include "remoteflash/log.h"
#include "remoteflash/x11_error_trap.h"
#include "shared_state.h"
#include "x11_display.h"

namespace {

// X11 CLIPBOARD selection: the owner serves every paste itself, so this
// thread owns a hidden window, answers SelectionRequest while it holds the
// selection, and watches ownership changes through XFixes to detect local
// copies.
class X11Clipboard {
public:
    bool open() {
        if (!dpy_)
            return false;
        Display* d = dpy_.get();
        int error = 0;
        if (!XFixesQueryExtension(d, &fixesEvent_, &error)) {
            remoteflash::log::warn("clipboard: XFixes missing, clipboard sync disabled\n");
            return false;
        }
        window_ = XCreateSimpleWindow(d, DefaultRootWindow(d), -10, -10, 1, 1, 0, 0, 0);
        clipboard_ = XInternAtom(d, "CLIPBOARD", False);
        utf8_ = XInternAtom(d, "UTF8_STRING", False);
        png_ = XInternAtom(d, "image/png", False);
        targets_ = XInternAtom(d, "TARGETS", False);
        text_ = XInternAtom(d, "TEXT", False);
        incr_ = XInternAtom(d, "INCR", False);
        property_ = XInternAtom(d, "REMOTEFLASH_CLIP", False);
        XSelectInput(d, window_, PropertyChangeMask);
        XFixesSelectSelectionInput(d, window_, clipboard_,
                                   XFixesSetSelectionOwnerNotifyMask | XFixesSelectionWindowDestroyNotifyMask |
                                       XFixesSelectionClientCloseNotifyMask);
        XFlush(d);
        return true;
    }

    ~X11Clipboard() {
        if (dpy_ && window_)
            XDestroyWindow(dpy_.get(), window_);
    }

    bool write(uint8_t mode, const std::string& data,
               const std::shared_ptr<remoteflash::ClipFileContentSource>& = {}) {
        if (mode != static_cast<uint8_t>(remoteflash::ClipMode::Text) &&
            mode != static_cast<uint8_t>(remoteflash::ClipMode::Png))
            return false;
        owned_ = std::make_shared<const std::string>(data);
        ownedTarget_ = mode == static_cast<uint8_t>(remoteflash::ClipMode::Png) ? png_ : utf8_;
        XSetSelectionOwner(dpy_.get(), clipboard_, window_, CurrentTime);
        XFlush(dpy_.get());
        return XGetSelectionOwner(dpy_.get(), clipboard_) == window_;
    }

    bool clear() {
        owned_.reset();
        XSetSelectionOwner(dpy_.get(), clipboard_, None, CurrentTime);
        XFlush(dpy_.get());
        return true;
    }

    void remoteHandled() {}
    void clearRemoteFiles() {}
    std::optional<LocalClip> pollLocalChange() {
        if (pump(100))
            return read();
        return std::nullopt;
    }
    void finishPoll() {}

private:
    // Serves pending requests; returns true once another client took (or
    // dropped) the selection, which counts as a local clipboard change.
    bool pump(int timeoutMs) {
        Display* d = dpy_.get();
        if (XPending(d) == 0) {
            pollfd pfd{ConnectionNumber(d), POLLIN, 0};
            poll(&pfd, 1, timeoutMs);
        }
        bool changed = false;
        while (XPending(d) > 0) {
            XEvent ev;
            XNextEvent(d, &ev);
            if (ev.type == SelectionRequest) {
                serve(ev.xselectionrequest);
            } else if (ev.type == PropertyNotify) {
                advance(ev.xproperty);
            } else if (ev.type == fixesEvent_ + XFixesSelectionNotify) {
                const auto& n = reinterpret_cast<const XFixesSelectionNotifyEvent&>(ev);
                if (n.selection == clipboard_ && n.owner != window_)
                    changed = true;
            }
        }
        const auto now = remoteflash::nowUs();
        std::erase_if(sends_, [now](const auto& send) { return send.deadline < now; });
        return changed;
    }

    std::optional<LocalClip> read() {
        using namespace remoteflash;
        Display* d = dpy_.get();
        const Window owner = XGetSelectionOwner(d, clipboard_);
        if (owner == None)
            return LocalClip{static_cast<uint8_t>(ClipMode::Clear), {}};
        if (owner == window_)
            return std::nullopt;
        auto text = request(utf8_, kClipTextMaxBytes);
        if (text && !text->empty())
            return LocalClip{static_cast<uint8_t>(ClipMode::Text), std::move(*text)};
        auto png = request(png_, kClipPngMaxBytes);
        if (png && isClipboardPng(*png))
            return LocalClip{static_cast<uint8_t>(ClipMode::Png), std::move(*png)};
        if (!text || !png || !png->empty())
            return LocalClip{};
        return LocalClip{static_cast<uint8_t>(ClipMode::Clear), {}};
    }

    std::optional<std::string> request(Atom target, size_t cap) {
        Display* d = dpy_.get();
        XDeleteProperty(d, window_, property_);
        XEvent ev;
        while (XCheckTypedWindowEvent(d, window_, PropertyNotify, &ev)) {
        }
        XConvertSelection(d, clipboard_, target, property_, window_, CurrentTime);
        XFlush(d);
        const uint64_t deadline = remoteflash::nowUs() + 500'000;
        while (remoteflash::nowUs() < deadline) {
            if (XCheckTypedWindowEvent(d, window_, SelectionNotify, &ev)) {
                if (ev.xselection.target != target)
                    continue;
                if (ev.xselection.property == None)
                    return std::string();
                // Drop the notify for the initial property, not the INCR
                // chunks that the owner writes after we delete it.
                while (XCheckTypedWindowEvent(d, window_, PropertyNotify, &ev)) {
                }
                Atom type{};
                auto first = readProperty(cap, type);
                if (first && type == incr_)
                    return receiveIncremental(cap);
                return first;
            }
            if (XCheckTypedEvent(d, SelectionRequest, &ev)) {
                serve(ev.xselectionrequest);
                continue;
            }
            pollfd pfd{ConnectionNumber(d), POLLIN, 0};
            poll(&pfd, 1, 20);
        }
        return std::nullopt;
    }

    std::optional<std::string> readProperty(size_t cap, Atom& type) {
        Display* d = dpy_.get();
        int format = 0;
        unsigned long items = 0, remaining = 0;
        unsigned char* data = nullptr;
        if (XGetWindowProperty(d, window_, property_, 0, static_cast<long>((cap + 3) / 4), True, AnyPropertyType, &type,
                               &format, &items, &remaining, &data) != Success)
            return std::nullopt;
        std::string out;
        const bool tooLarge = remaining != 0 || (format == 8 && items > cap) ||
                              (data && type == incr_ && format == 32 && items == 1 &&
                               *reinterpret_cast<const unsigned long*>(data) > cap);
        if (data && !tooLarge && type != incr_ && format == 8)
            out.assign(reinterpret_cast<const char*>(data), items);
        if (data)
            XFree(data);
        if (tooLarge) {
            XDeleteProperty(d, window_, property_);
            remoteflash::log::warn("clipboard: X11 selection exceeds the transfer size limit\n");
            return std::nullopt;
        }
        return out;
    }

    std::optional<std::string> receiveIncremental(size_t cap) {
        Display* d = dpy_.get();
        const uint64_t deadline = remoteflash::nowUs() + 3'000'000;
        std::string data;
        while (remoteflash::nowUs() < deadline) {
            XEvent ev;
            if (XCheckTypedWindowEvent(d, window_, PropertyNotify, &ev)) {
                if (ev.xproperty.atom != property_ || ev.xproperty.state != PropertyNewValue)
                    continue;
                Atom type{};
                auto chunk = readProperty(cap - data.size(), type);
                if (!chunk || type == incr_)
                    return std::nullopt;
                if (chunk->empty())
                    return data;
                data += *chunk;
                continue;
            }
            pollfd pfd{ConnectionNumber(d), POLLIN, 0};
            poll(&pfd, 1, 20);
        }
        return std::nullopt;
    }

    void serve(const XSelectionRequestEvent& req) {
        Display* d = dpy_.get();
        remoteflash::x11::ErrorTrap trap(d);
        XSelectionEvent reply{};
        reply.type = SelectionNotify;
        reply.display = d;
        reply.requestor = req.requestor;
        reply.selection = req.selection;
        reply.target = req.target;
        reply.time = req.time;
        reply.property = None;
        const Atom property = req.property != None ? req.property : req.target;
        if (req.selection == clipboard_ && owned_) {
            if (req.target == targets_) {
                const Atom supported[] = {targets_, ownedTarget_, XA_STRING, text_};
                XChangeProperty(d, req.requestor, property, XA_ATOM, 32, PropModeReplace,
                                reinterpret_cast<const unsigned char*>(supported), ownedTarget_ == png_ ? 2 : 4);
                reply.property = property;
            } else if (req.target == ownedTarget_ ||
                       (ownedTarget_ == utf8_ && (req.target == XA_STRING || req.target == text_))) {
                const Atom type = req.target == XA_STRING ? XA_STRING : ownedTarget_;
                if (owned_->size() <= kPropertyChunk) {
                    XChangeProperty(d, req.requestor, property, type, 8, PropModeReplace,
                                    reinterpret_cast<const unsigned char*>(owned_->data()),
                                    static_cast<int>(owned_->size()));
                    reply.property = property;
                } else if (sends_.size() < 4 && std::none_of(sends_.begin(), sends_.end(), [&](const auto& send) {
                               return send.window == req.requestor && send.property == property;
                           })) {
                    XSelectInput(d, req.requestor, PropertyChangeMask);
                    const unsigned long size = owned_->size();
                    XChangeProperty(d, req.requestor, property, incr_, 32, PropModeReplace,
                                    reinterpret_cast<const unsigned char*>(&size), 1);
                    sends_.push_back({req.requestor, property, type, owned_, 0, remoteflash::nowUs() + 3'000'000});
                    reply.property = property;
                }
            }
        }
        XSendEvent(d, req.requestor, False, NoEventMask, reinterpret_cast<XEvent*>(&reply));
        if (trap.failed())
            std::erase_if(sends_, [&](const auto& send) { return send.window == req.requestor; });
    }

    void advance(const XPropertyEvent& event) {
        if (event.state != PropertyDelete)
            return;
        const auto it = std::find_if(sends_.begin(), sends_.end(), [&](const auto& send) {
            return send.window == event.window && send.property == event.atom;
        });
        if (it == sends_.end())
            return;
        remoteflash::x11::ErrorTrap trap(dpy_.get());
        const size_t len = std::min(kPropertyChunk, it->data->size() - it->offset);
        XChangeProperty(dpy_.get(), it->window, it->property, it->type, 8, PropModeReplace,
                        reinterpret_cast<const unsigned char*>(it->data->data() + it->offset), static_cast<int>(len));
        it->offset += len;
        if (trap.failed() || len == 0)
            sends_.erase(it);
    }

    struct IncrementalSend {
        Window window;
        Atom property;
        Atom type;
        std::shared_ptr<const std::string> data;
        size_t offset;
        uint64_t deadline;
    };
    static constexpr size_t kPropertyChunk = 64 * 1024;
    remoteflash::x11::DisplayConnection dpy_;
    Window window_ = 0;
    int fixesEvent_ = 0;
    Atom clipboard_ = None, utf8_ = None, png_ = None, targets_ = None, text_ = None, incr_ = None, property_ = None,
         ownedTarget_ = None;
    std::shared_ptr<const std::string> owned_;
    std::vector<IncrementalSend> sends_;
};

}  // namespace

void clipboardThread(ClipboardState& clip) {
    X11Clipboard board;
    if (!board.open()) {
        remoteflash::log::warn("clipboard: X11 clipboard unavailable\n");
        return;
    }
    runClipboardWorker(clip, board, g_shared.run, 32);
}
