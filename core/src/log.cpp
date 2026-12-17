#include "remoteflash/log.h"

#include <spdlog/sinks/daily_file_sink.h>
#include <spdlog/sinks/stdout_sinks.h>
#include <spdlog/spdlog.h>

#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <memory>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

namespace remoteflash::log {

namespace {

constexpr int kRetentionDays = 7;

std::mutex g_mutex;
std::shared_ptr<spdlog::logger> g_logger;
std::string g_appName;
bool g_fileLogging = false;
std::filesystem::path g_dirOverride;

std::filesystem::path baseDir() {
    if (!g_dirOverride.empty())
        return g_dirOverride;
#ifdef _WIN32
    if (const char* appdata = std::getenv("APPDATA"); appdata && *appdata)
        return std::filesystem::path(appdata) / "remoteflash" / "logs";
    return std::filesystem::temp_directory_path() / "remoteflash" / "logs";
#else
    if (const char* xdg = std::getenv("XDG_CONFIG_HOME"); xdg && *xdg)
        return std::filesystem::path(xdg) / "remoteflash" / "logs";
    if (const char* home = std::getenv("HOME"); home && *home)
        return std::filesystem::path(home) / ".config" / "remoteflash" / "logs";
    return std::filesystem::temp_directory_path() / "remoteflash" / "logs";
#endif
}

void pruneOld(const std::filesystem::path& d) {
    std::error_code ec;
    if (!std::filesystem::is_directory(d, ec))
        return;
    const auto cutoff = std::filesystem::file_time_type::clock::now() - std::chrono::hours(24 * kRetentionDays);
    for (const auto& entry : std::filesystem::directory_iterator(d, ec)) {
        if (entry.path().extension() != ".log")
            continue;
        std::error_code ec2;
        const auto written = entry.last_write_time(ec2);
        if (!ec2 && written < cutoff)
            std::filesystem::remove(entry.path(), ec2);
    }
}

std::shared_ptr<spdlog::sinks::sink> consoleSink() {
    auto sink = std::make_shared<spdlog::sinks::stdout_sink_mt>();
    // Bare messages: the control center parses host stdout line by line, so the
    // console half of the logging system must not decorate anything.
    sink->set_pattern("%v");
    return sink;
}

std::shared_ptr<spdlog::sinks::sink> fileSink(const std::string& appName) {
    const auto file = dir() / (appName + "_%Y-%m-%d.log");
    // Rotates at midnight; the date in the file name is what pruning keys off.
    auto sink = std::make_shared<spdlog::sinks::daily_file_format_sink_mt>(file.string(), 0, 0);
    sink->set_pattern("[%Y-%m-%d %H:%M:%S.%e] [%l] [t%t] %v");
    return sink;
}

std::shared_ptr<spdlog::logger> makeLogger(bool withFile) {
    std::vector<spdlog::sink_ptr> sinks;
    sinks.push_back(consoleSink());
    if (withFile) {
        try {
            sinks.push_back(fileSink(g_appName));
        } catch (const spdlog::spdlog_ex&) {
            // No file then; console-only logging still beats crashing at startup.
        }
    }
    auto logger = std::make_shared<spdlog::logger>("remoteflash", sinks.begin(), sinks.end());
    logger->set_level(spdlog::level::debug);
    // Stats parsing by the control center is line based and realtime, and crash
    // forensics want the tail of the file: everything flushes immediately.
    logger->flush_on(spdlog::level::trace);
    return logger;
}

std::shared_ptr<spdlog::logger> logger() {
    std::lock_guard lk(g_mutex);
    if (!g_logger)
        g_logger = makeLogger(false);
    return g_logger;
}

std::string format(const char* fmt, va_list ap) {
    char stack[2048];
    va_list apCopy;
    va_copy(apCopy, ap);
    const int needed = std::vsnprintf(stack, sizeof(stack), fmt, apCopy);
    va_end(apCopy);
    if (needed < 0)
        return {};
    if (static_cast<size_t>(needed) < sizeof(stack))
        return std::string(stack, static_cast<size_t>(needed));
    std::string heap(static_cast<size_t>(needed) + 1, '\0');
    std::vsnprintf(heap.data(), heap.size(), fmt, ap);
    heap.resize(static_cast<size_t>(needed));
    return heap;
}

void writeConsoleLine(std::string_view text) {
    std::string line(text);
    while (!line.empty() && (line.back() == '\n' || line.back() == '\r'))
        line.pop_back();
    line.push_back('\n');
    // One fwrite is intentionally the whole line: concurrent console loggers
    // may alternate lines but never split one.
    std::lock_guard lk(g_mutex);
    std::fwrite(line.data(), 1, line.size(), stdout);
    std::fflush(stdout);
}

void write(spdlog::level::level_enum level, const char* fmt, va_list ap) {
    std::string text = format(fmt, ap);
    while (!text.empty() && (text.back() == '\n' || text.back() == '\r'))
        text.pop_back();
    if (!text.empty())
        logger()->log(level, spdlog::string_view_t(text.data(), text.size()));
}

}  // namespace

std::filesystem::path dir() {
    return baseDir();
}

void init(const char* appName, const std::filesystem::path& dirOverride) {
    {
        std::lock_guard lk(g_mutex);
        if (g_fileLogging)
            return;
        g_appName = appName;
        g_dirOverride = dirOverride;
        std::error_code ec;
        std::filesystem::create_directories(baseDir(), ec);
        pruneOld(baseDir());
        g_logger = makeLogger(true);
        g_fileLogging = true;
    }
    // Long-running processes (the share backend can stream for days) must not
    // accumulate files forever, so pruning repeats hourly in the background.
    std::thread([] {
        for (;;) {
            std::this_thread::sleep_for(std::chrono::hours(1));
            pruneOld(baseDir());
        }
    }).detach();
    info("logging to %s", (dir() / (std::string(appName) + "_<date>.log")).string().c_str());
}

void shutdown() {
    std::lock_guard lk(g_mutex);
    if (g_logger)
        g_logger->flush();
}

int clearAll() {
    {
        // Drop the file sink first: our own current log file is otherwise
        // locked against deletion on Windows. Console output continues.
        std::lock_guard lk(g_mutex);
        if (g_fileLogging)
            g_logger = makeLogger(false);
    }

    int failures = 0;
    std::error_code ec;
    const auto d = baseDir();
    if (std::filesystem::is_directory(d, ec)) {
        for (const auto& entry : std::filesystem::directory_iterator(d, ec)) {
            if (entry.path().extension() != ".log")
                continue;
            std::error_code ec2;
            std::filesystem::remove(entry.path(), ec2);
            if (ec2)
                ++failures;
        }
    }

    {
        std::lock_guard lk(g_mutex);
        if (g_fileLogging)
            g_logger = makeLogger(true);
    }
    if (failures == 0)
        info("log files cleared");
    else
        warn("log files cleared, %d file(s) still locked by running processes", failures);
    return failures;
}

#define REMOTEFLASH_LOG_FN(name, level) \
    void name(const char* fmt, ...) {   \
        va_list ap;                     \
        va_start(ap, fmt);              \
        write(level, fmt, ap);          \
        va_end(ap);                     \
    }
REMOTEFLASH_LOG_FN(debug, spdlog::level::debug)
REMOTEFLASH_LOG_FN(info, spdlog::level::info)
REMOTEFLASH_LOG_FN(warn, spdlog::level::warn)
REMOTEFLASH_LOG_FN(error, spdlog::level::err)
#undef REMOTEFLASH_LOG_FN

void consoleOnly(const char* fmt, ...) {
    va_list ap;
    va_start(ap, fmt);
    const std::string text = format(fmt, ap);
    va_end(ap);
    if (!text.empty())
        writeConsoleLine(text);
}

void event(const char* name, const char* value) {
    std::string line = kEventPrefix;
    line += name;
    if (value && *value) {
        line.push_back(' ');
        line += value;
    }
    writeConsoleLine(line);
}

}  // namespace remoteflash::log
