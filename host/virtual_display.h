#pragma once

#include <memory>

#include "remoteflash/protocol.h"

// Owned and called exclusively by the capture thread. Restore explicitly before shutdown.
class HostVirtualDisplay {
public:
    HostVirtualDisplay();
    ~HostVirtualDisplay();
    HostVirtualDisplay(const HostVirtualDisplay&) = delete;
    HostVirtualDisplay& operator=(const HostVirtualDisplay&) = delete;

    remoteflash::VirtualDisplayStatus add(int originalIndex, int& targetIndex);
    remoteflash::VirtualDisplayStatus restore(int& targetIndex);
    bool pending() const;
    int originalOutput() const;
    void abandon();

private:
    struct State;
    std::unique_ptr<State> state_;
};
