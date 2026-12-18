#pragma once

#include <chrono>
#include <condition_variable>
#include <fstream>
#include <mutex>
#include <optional>
#include <sstream>
#include <thread>
#include <vector>
#include "remoteflash/os.h"
#include "remoteflash/protocol.h"
#include "remoteflash/system_cpu_counter.h"
#ifdef RF_OS_WINDOWS
#include <windows.h>
#else
#include <sys/sysinfo.h>
#endif

// One worker per host, shared by all sessions. Destruction wakes and joins it.
// OS queries never run on the input, capture or network threads.
class SystemStatusSampler {
public:
    SystemStatusSampler() : worker_([this] { run(); }) {}
    ~SystemStatusSampler() {
        {
            std::lock_guard lock(mutex_);
            stop_ = true;
        }
        wake_.notify_all();
        worker_.join();
    }
    std::pair<uint64_t, remoteflash::HostStatusMsg> snapshot() {
        std::lock_guard lock(mutex_);
        return {revision_, sample_};
    }

private:
#ifdef RF_OS_WINDOWS
    // Actual active masks cover sparse groups and identify topology changes.
    static std::vector<KAFFINITY> processorTopology() {
        DWORD bytes = 0;
        GetLogicalProcessorInformationEx(RelationGroup, nullptr, &bytes);
        if (bytes == 0)
            return {};
        // Aligned storage for the variable-length Windows structure.
        std::vector<uint64_t> storage((bytes + sizeof(uint64_t) - 1) / sizeof(uint64_t));
        auto* info = reinterpret_cast<PSYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX>(storage.data());
        if (!GetLogicalProcessorInformationEx(RelationGroup, info, &bytes) || info->Relationship != RelationGroup ||
            info->Group.ActiveGroupCount == 0)
            return {};
        std::vector<KAFFINITY> masks;
        for (WORD group = 0; group < info->Group.ActiveGroupCount; ++group) {
            const auto mask = info->Group.GroupInfo[group].ActiveProcessorMask;
            if (mask == 0)
                return {};
            masks.push_back(mask);
        }
        return masks;
    }
    std::optional<uint16_t> collectWindowsCpu() {
        const auto topology = processorTopology();
        GROUP_AFFINITY original{};
        const HANDLE thread = GetCurrentThread();
        if (topology.empty() || !GetThreadGroupAffinity(thread, &original)) {
            counter_.reset();
            cpuTopology_.clear();
            return {};
        }
        uint64_t total = 0, idleTotal = 0;
        bool success = true;
        auto ticks = [](FILETIME f) { return (uint64_t(f.dwHighDateTime) << 32) | f.dwLowDateTime; };
        for (size_t group = 0; group < topology.size(); ++group) {
            GROUP_AFFINITY affinity{};
            affinity.Group = static_cast<WORD>(group);
            affinity.Mask = topology[group];
            FILETIME idle{}, kernel{}, user{};
            // SetThreadGroupAffinity explicitly changes this worker's primary
            // group, so GetSystemTimes covers exactly this group.
            if (!SetThreadGroupAffinity(thread, &affinity, nullptr) || !GetSystemTimes(&idle, &kernel, &user)) {
                success = false;
                break;
            }
            total += ticks(kernel) + ticks(user);
            idleTotal += ticks(idle);
        }
        // Always attempt restoration, including after a partial sampling failure.
        if (!SetThreadGroupAffinity(thread, &original, nullptr))
            success = false;
        if (!success || processorTopology() != topology) {
            counter_.reset();
            cpuTopology_.clear();
            return {};
        }
        if (cpuTopology_ != topology)
            counter_.reset();
        cpuTopology_ = topology;
        return counter_.update(total, idleTotal);
    }
#endif
    remoteflash::HostStatusMsg collect() {
        using namespace remoteflash;
        HostStatusMsg sample;
        std::optional<uint16_t> cpu;
#ifdef RF_OS_WINDOWS
        cpu = collectWindowsCpu();
        MEMORYSTATUSEX memory{};
        memory.dwLength = sizeof(memory);
        if (GlobalMemoryStatusEx(&memory) && memory.ullTotalPhys > 0 && memory.ullAvailPhys <= memory.ullTotalPhys) {
            sample.valid |= kHostStatusMemory;
            sample.memoryTotalBytes = memory.ullTotalPhys;
            sample.memoryUsedBytes = memory.ullTotalPhys - memory.ullAvailPhys;
        }
        sample.uptimeSeconds = GetTickCount64() / 1000;
        sample.valid |= kHostStatusUptime;
#else
        std::ifstream stat("/proc/stat");
        std::string line, label;
        uint64_t user = 0, nice = 0, system = 0, idle = 0, wait = 0, irq = 0, soft = 0, steal = 0;
        if (std::getline(stat, line)) {
            std::istringstream fields(line);
            if ((fields >> label >> user >> nice >> system >> idle >> wait >> irq >> soft >> steal) && label == "cpu")
                cpu = counter_.update(user + nice + system + idle + wait + irq + soft + steal, idle + wait);
            else
                counter_.reset();
        } else
            counter_.reset();
        std::ifstream mem("/proc/meminfo");
        uint64_t total = 0, available = 0;
        bool haveTotal = false, haveAvailable = false;
        while (std::getline(mem, line)) {
            std::istringstream fields(line);
            uint64_t value;
            std::string unit;
            if (!(fields >> label >> value >> unit) || unit != "kB")
                continue;
            if (label == "MemTotal:") {
                total = value;
                haveTotal = true;
            }
            if (label == "MemAvailable:") {
                available = value;
                haveAvailable = true;
            }
        }
        if (haveTotal && haveAvailable && total > 0 && available <= total && total <= UINT64_MAX / 1024) {
            sample.valid |= kHostStatusMemory;
            sample.memoryTotalBytes = total * 1024;
            sample.memoryUsedBytes = (total - available) * 1024;
        }
        struct sysinfo info{};
        if (sysinfo(&info) == 0 && info.uptime >= 0) {
            sample.valid |= kHostStatusUptime;
            sample.uptimeSeconds = static_cast<uint64_t>(info.uptime);
        }
#endif
        if (cpu) {
            sample.valid |= kHostStatusCpu;
            sample.cpuBasisPoints = *cpu;
        }
        return sample;
    }
    void run() {
        for (;;) {
            auto sample = collect();
            std::unique_lock lock(mutex_);
            sample_ = sample;
            ++revision_;
            if (wake_.wait_for(lock, std::chrono::seconds(1), [this] { return stop_; }))
                return;
        }
    }
    remoteflash::SystemCpuCounter counter_;
#ifdef RF_OS_WINDOWS
    std::vector<KAFFINITY> cpuTopology_;
#endif
    std::mutex mutex_;
    std::condition_variable wake_;
    bool stop_ = false;
    uint64_t revision_ = 0;
    remoteflash::HostStatusMsg sample_;
    std::thread worker_;
};
