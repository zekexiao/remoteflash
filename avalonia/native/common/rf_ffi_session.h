#pragma once

#include <atomic>
#include <memory>
#include <mutex>

#include "remoteflash/os.h"
#include "stream_client.h"

#ifndef RF_OS_WINDOWS
#define RF_INTERNAL __attribute__((visibility("hidden")))
#else
#define RF_INTERNAL
#endif

struct RF_INTERNAL FfiSession {
    FfiSession();
    virtual ~FfiSession() = default;

    virtual void onStarted() = 0;
    virtual void onStopping() = 0;
    virtual void setVideoWindow(void*) {}
    virtual void setAndroidSurface(void*, void*) {}
    virtual void setKeyboardCapture(bool) {}
    virtual void setRemoteCursorVisible(bool) {}

    remoteflash::StreamClient client;
#ifndef RF_OS_ANDROID
    std::atomic<bool> started{false};
    // Serializes desktop start/stop with renderer attachment.
    std::mutex lifecycleMutex;
#endif
};

// An Android call retains the session in case the UI removes its handle while
// a worker is still using it. Desktop calls are serialized by their callers.
#ifdef RF_OS_ANDROID
using FfiSessionOwner = std::shared_ptr<FfiSession>;
#else
using FfiSessionOwner = std::unique_ptr<FfiSession>;
#endif

RF_INTERNAL FfiSessionOwner makeFfiSession();

#undef RF_INTERNAL
