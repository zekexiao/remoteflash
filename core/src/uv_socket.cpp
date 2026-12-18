#include "remoteflash/uv_socket.h"
#include "remoteflash/os.h"

#include <uv.h>

#ifdef RF_OS_WINDOWS
using socklen_type = int;
#else
#include <sys/socket.h>
using socklen_type = socklen_t;
#endif

#include <future>

#include "remoteflash/log.h"

namespace remoteflash {

namespace {

sockaddr_in toSockaddr(const Endpoint& e) {
    sockaddr_in a{};
    a.sin_family = AF_INET;
    a.sin_addr.s_addr = e.ip;
    a.sin_port = htons(e.port);
    return a;
}

struct LoopState {
    UvSocket* self = nullptr;
    uv_udp_t* udp = nullptr;
    uv_async_t* async = nullptr;
    uv_timer_t* timer = nullptr;
};

void onAlloc(uv_handle_t*, size_t, uv_buf_t* buf) {
    // Large enough for any remoteflash datagram; stable thread-local storage,
    // no per-packet allocation.
    static thread_local char storage[64 * 1024];
    buf->base = storage;
    buf->len = sizeof(storage);
}

void onRecv(uv_udp_t* udp, ssize_t nread, const uv_buf_t* buf, const sockaddr* addr, unsigned) {
    if (nread <= 0 || !addr)
        return;
    auto* st = static_cast<LoopState*>(udp->data);
    const auto* sa = reinterpret_cast<const sockaddr_in*>(addr);
    st->self->recvCb_(Endpoint{sa->sin_addr.s_addr, ntohs(sa->sin_port)}, reinterpret_cast<const uint8_t*>(buf->base),
                      static_cast<size_t>(nread));
}

void flushSends(LoopState* st) {
    std::deque<UvSocket::QueuedSend> pending;
    {
        std::lock_guard lk(st->self->sendMutex_);
        pending.swap(st->self->sendQueue_);
        st->self->queuedVideoBytes_ = 0;
    }
    for (const auto& p : pending) {
        sockaddr_in dest = toSockaddr(p.to);
        uv_buf_t b = uv_buf_init(const_cast<char*>(reinterpret_cast<const char*>(p.data.data())),
                                 static_cast<unsigned int>(p.data.size()));
        // try_send: congestion drops, matching plain network loss. Never queue
        // inside libuv - stale video is worse than lost video.
        uv_udp_try_send(st->udp, &b, 1, reinterpret_cast<const sockaddr*>(&dest));
    }
}

void flushTasks(LoopState* st) {
    std::deque<std::function<void()>> tasks;
    {
        std::lock_guard lk(st->self->sendMutex_);
        tasks.swap(st->self->tasks_);
    }
    for (auto& t : tasks)
        t();
}

void onAsync(uv_async_t* async) {
    auto* st = static_cast<LoopState*>(async->data);
    flushSends(st);
    flushTasks(st);
    if (!st->self->stopping_.load())
        return;
    // Shutdown: close every handle; uv_run returns once all are closed.
    st->self->directFd_.store(-1, std::memory_order_release);
    uv_udp_recv_stop(st->udp);
    uv_close(reinterpret_cast<uv_handle_t*>(st->udp), nullptr);
    uv_close(reinterpret_cast<uv_handle_t*>(st->async), nullptr);
    uv_close(reinterpret_cast<uv_handle_t*>(st->timer), nullptr);
}

void onTimer(uv_timer_t* timer) {
    auto* st = static_cast<LoopState*>(timer->data);
    flushTasks(st);
    if (st->self->housekeeping_)
        st->self->housekeeping_();
    // Sends flushed here too, so a full queue never waits for the next wakeup
    // edge if the wakeup itself was coalesced away.
    flushSends(static_cast<LoopState*>(timer->data));
}

}  // namespace

UvSocket::~UvSocket() {
    close();
}

bool UvSocket::open(uint16_t bindPort, ReceiveCallback cb, int bufferBytes) {
    if (thread_.joinable())
        return false;
    recvCb_ = std::move(cb);
    stopping_.store(false);

    std::promise<bool> bound;
    auto boundFuture = bound.get_future();

    thread_ = std::thread([this, bindPort, bufferBytes, &bound] {
        uv_loop_t loop;
        uv_loop_init(&loop);

        uv_udp_t udp;
        uv_async_t async;
        uv_timer_t timer;
        uv_udp_init(&loop, &udp);
        uv_async_init(&loop, &async, onAsync);
        uv_timer_init(&loop, &timer);

        int rcvbuf = bufferBytes;
        uv_recv_buffer_size(reinterpret_cast<uv_handle_t*>(&udp), &rcvbuf);
        int sndbuf = bufferBytes;
        uv_send_buffer_size(reinterpret_cast<uv_handle_t*>(&udp), &sndbuf);

        LoopState st;
        st.self = this;
        st.udp = &udp;
        st.async = &async;
        st.timer = &timer;
        udp.data = &st;
        async.data = &st;
        timer.data = &st;

        sockaddr_in bindAddr{};
        bindAddr.sin_family = AF_INET;
        bindAddr.sin_addr.s_addr = htonl(INADDR_ANY);
        bindAddr.sin_port = htons(bindPort);

        bool ok = uv_udp_bind(&udp, reinterpret_cast<const sockaddr*>(&bindAddr), 0) == 0;
        if (ok) {
            uv_udp_recv_start(&udp, onAlloc, onRecv);
            uv_timer_start(&timer, onTimer, housekeepingMs_, housekeepingMs_);
            async_ = &async;  // published only while the handle is guaranteed alive
            // Publish the raw socket for direct video sends: the kernel
            // serializes concurrent sendto/recvfrom on one UDP socket, and
            // libuv only ever reads, so the media thread can transmit without
            // the copy-and-wake round trip through this loop.
            uv_os_fd_t osfd{};
            if (uv_fileno(reinterpret_cast<uv_handle_t*>(&udp), &osfd) == 0)
                // uv_os_fd_t is a HANDLE on Windows and an int elsewhere; a
                // plain value-cast covers both.
                directFd_.store((intptr_t)osfd, std::memory_order_release);
        }
        bound.set_value(ok);
        if (ok) {
            uv_run(&loop, UV_RUN_DEFAULT);
        } else {
            uv_close(reinterpret_cast<uv_handle_t*>(&udp), nullptr);
            uv_close(reinterpret_cast<uv_handle_t*>(&async), nullptr);
            uv_close(reinterpret_cast<uv_handle_t*>(&timer), nullptr);
            uv_run(&loop, UV_RUN_DEFAULT);  // let the closes complete
        }
        uv_loop_close(&loop);
    });

    if (!boundFuture.get()) {
        thread_.join();
        return false;
    }
    return true;
}

void UvSocket::close() {
    if (!thread_.joinable())
        return;
    stopping_.store(true);
    if (async_)
        uv_async_send(static_cast<uv_async_t*>(async_));
    thread_.join();
    async_ = nullptr;
}

void UvSocket::send(const Endpoint& to, std::span<const uint8_t> data) {
    {
        std::lock_guard lk(sendMutex_);
        sendQueue_.push_back(QueuedSend{to, std::vector<uint8_t>(data.begin(), data.end())});
    }
    if (async_)
        uv_async_send(static_cast<uv_async_t*>(async_));
}

void UvSocket::sendVideo(const Endpoint& to, std::span<const uint8_t> data) {
    // Fast path: transmit straight from the calling thread. UDP sockets are
    // thread-safe for concurrent send/recv at the OS level and libuv only
    // reads from this one, so skipping the queue is safe. The media thread
    // paces itself, which means the queue it would feed is empty in practice
    // - yet every datagram still paid a heap copy, a lock, a wakeup and a
    // loop-thread round trip. The socket is non-blocking, so a full kernel
    // buffer fails the sendto: the same congestion drop try_send produced.
    const intptr_t fd = directFd_.load(std::memory_order_acquire);
    if (fd >= 0) {
        const sockaddr_in a = toSockaddr(to);
        ::sendto(static_cast<decltype(::socket(0, 0, 0))>(fd), reinterpret_cast<const char*>(data.data()),
                 static_cast<int>(data.size()), 0, reinterpret_cast<const sockaddr*>(&a),
                 static_cast<socklen_type>(sizeof(a)));
        return;
    }
    {
        std::lock_guard lk(sendMutex_);
        if (queuedVideoBytes_ + data.size() > kMaxQueuedVideoBytes) {
            const uint64_t dropped = ++droppedVideoSends_;
            if (dropped == 1 || dropped % 4096 == 0)
                remoteflash::log::warn("udp: video backlog %.1f MiB, dropped %llu datagrams\n",
                                       static_cast<double>(queuedVideoBytes_) / (1024.0 * 1024.0),
                                       static_cast<unsigned long long>(dropped));
            // Drop the newest datagrams rather than evicting the queue: the
            // already-queued frame chains survive, and the receiver recovers
            // the interrupted frame via NACK or the next keyframe. Memory
            // stays bounded either way.
        }
        queuedVideoBytes_ += data.size();
        sendQueue_.push_back(QueuedSend{to, std::vector<uint8_t>(data.begin(), data.end())});
    }
    if (async_)
        uv_async_send(static_cast<uv_async_t*>(async_));
}

void UvSocket::post(std::function<void()> task) {
    {
        std::lock_guard lk(sendMutex_);
        tasks_.push_back(std::move(task));
    }
    if (async_)
        uv_async_send(static_cast<uv_async_t*>(async_));
}

void UvSocket::setHousekeeping(std::function<void()> cb, uint64_t intervalMs) {
    housekeeping_ = std::move(cb);
    housekeepingMs_ = intervalMs;
}

}  // namespace remoteflash
