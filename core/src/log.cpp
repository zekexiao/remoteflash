#include "remoteflash/log.h"
#include "remoteflash/os.h"

#include <spdlog/sinks/daily_file_sink.h>
#include <spdlog/sinks/stdout_sinks.h>
#include <spdlog/spdlog.h>

#include <chrono>
#include <cstdarg>
#include <cstdio>
#include <cstdlib>
#include <ctime>
#include <exception>
#include <memory>
#include <mutex>
#include <string>
#include <string_view>
#include <thread>
#include <vector>

namespace remoteflash::log {

namespace {

constexpr int kDefaultRetentionDays = 7;

std::mutex g_mutex;
std::shared_ptr<spdlog::logger> g_logger;
std::string g_appName;
bool g_fileLogging = false;
bool g_initialized = false;
std::filesystem::path g_dirOverride;

std::filesystem::path baseDir() {
    if (!g_dirOverride.empty())
        return g_dirOverride;
#ifdef RF_OS_WINDOWS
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

bool parseDigits(std::string_view text, int& value) {
    if (text.empty() || text.size() > 4)
        return false;
    int result = 0;
    for (const char ch : text) {
        if (ch < '0' || ch > '9')
            return false;
        result = result * 10 + (ch - '0');
    }
    value = result;
    return true;
}

std::chrono::year_month_day localToday() {
    const auto now = std::chrono::system_clock::now();
    const std::time_t time = std::chrono::system_clock::to_time_t(now);
    std::tm tm{};
#ifdef RF_OS_WINDOWS
    if (localtime_s(&tm, &time) != 0)
        return {};
#else
    if (!localtime_r(&time, &tm))
        return {};
#endif
    return {std::chrono::year{tm.tm_year + 1900}, std::chrono::month{static_cast<unsigned>(tm.tm_mon + 1)},
            std::chrono::day{static_cast<unsigned>(tm.tm_mday)}};
}

std::chrono::sys_days dayOf(const std::chrono::year_month_day& date) {
    return std::chrono::sys_days{date};
}

bool isRegularNotLink(const std::filesystem::path& path) {
    std::error_code ec;
    const auto status = std::filesystem::symlink_status(path, ec);
    return !ec && std::filesystem::is_regular_file(status);
}

int pruneLogsAt(const std::filesystem::path& directory, const std::string& appName, int retentionDays,
                const std::chrono::year_month_day& today) {
    if (retentionDays <= 0)
        retentionDays = kDefaultRetentionDays;
    if (!today.ok())
        return 0;

    std::error_code ec;
    if (!std::filesystem::is_directory(directory, ec) || ec)
        return 0;

    const auto cutoff = dayOf(today) - std::chrono::days(retentionDays - 1);
    int removed = 0;
    std::filesystem::directory_iterator it(directory, std::filesystem::directory_options::skip_permission_denied, ec);
    const std::filesystem::directory_iterator end;
    while (!ec && it != end) {
        const auto path = it->path();
        it.increment(ec);
        try {
            if (!isRegularNotLink(path))
                continue;
            const std::string name = path.filename().string();
            std::chrono::year_month_day date{};
            if (!detail::parseLogFileName(name, appName, &date))
                continue;
            if (dayOf(date) >= cutoff)
                continue;
            std::error_code removeEc;
            std::filesystem::remove(path, removeEc);
            if (!removeEc)
                ++removed;
        } catch (const std::exception&) {
            // Best effort: an unreadable or vanishing entry must not stop cleanup.
        }
    }
    return removed;
}

int pruneLogsNow(const std::filesystem::path& directory, const std::string& appName, int retentionDays) {
    return pruneLogsAt(directory, appName, retentionDays, localToday());
}

std::string sanitizeLine(std::string text) {
    while (!text.empty() && (text.back() == '\n' || text.back() == '\r'))
        text.pop_back();
    // A message value (for example an FFmpeg error or a path returned by an
    // API) must not split one record into two or inject a fake record.
    std::string out;
    out.reserve(text.size());
    for (size_t i = 0; i < text.size(); ++i) {
        const char ch = text[i];
        if (ch == '\r') {
            out.push_back(' ');
            if (i + 1 < text.size() && text[i + 1] == '\n')
                ++i;
        } else if (ch == '\n' || ch == '\0') {
            out.push_back(' ');
        } else {
            out.push_back(ch);
        }
    }
    return out;
}

std::shared_ptr<spdlog::sinks::sink> consoleSink() {
    auto sink = std::make_shared<spdlog::sinks::stdout_sink_mt>();
    // Bare messages: the control center parses host stdout line by line, so the
    // console half of the logging system must not decorate anything.
    sink->set_pattern("%v");
    return sink;
}

std::shared_ptr<spdlog::sinks::sink> fileSink(const std::filesystem::path& directory, const std::string& appName) {
    const auto file = directory / (appName + "_%Y-%m-%d.log");
    // Rotates at local midnight; the date in the file name is what pruning keys off.
    auto sink = std::make_shared<spdlog::sinks::daily_file_format_sink_mt>(file.string(), 0, 0);
    sink->set_pattern("[%Y-%m-%d %H:%M:%S.%e] [%l] [%n] %v");
    return sink;
}

std::shared_ptr<spdlog::logger> makeLogger(bool withFile, bool* fileOpened = nullptr) {
    if (fileOpened)
        *fileOpened = false;
    std::vector<spdlog::sink_ptr> sinks;
    sinks.push_back(consoleSink());
    if (withFile) {
        try {
            sinks.push_back(fileSink(baseDir(), g_appName));
            if (fileOpened)
                *fileOpened = true;
        } catch (const std::exception&) {
            // No file then; console-only logging still beats crashing at startup.
        } catch (...) {
        }
    }
    const std::string name = g_appName.empty() ? "remoteflash" : g_appName;
    auto logger = std::make_shared<spdlog::logger>(name, sinks.begin(), sinks.end());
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
    std::string text = sanitizeLine(format(fmt, ap));
    if (text.empty())
        return;
    try {
        logger()->log(level, spdlog::string_view_t(text.data(), text.size()));
    } catch (const std::exception&) {
        // A full or suddenly unwritable log volume degrades to console-only
        // instead of taking the host or session down.
        std::lock_guard lk(g_mutex);
        if (g_fileLogging) {
            g_fileLogging = false;
            g_logger = makeLogger(false);
        }
    } catch (...) {
    }
}

bool initImpl(const char* appName, const std::filesystem::path& dirOverride, int retentionDays) {
    const std::string name = appName && *appName ? appName : "remoteflash";
    const int days = retentionDays > 0 ? retentionDays : kDefaultRetentionDays;
    std::filesystem::path directory;
    bool fileOpened = false;
    bool startThread = false;
    {
        std::lock_guard lk(g_mutex);
        if (g_initialized)
            return g_fileLogging;
        g_initialized = true;
        g_appName = name;
        g_dirOverride = dirOverride;
        directory = baseDir();
        std::error_code ec;
        std::filesystem::create_directories(directory, ec);
        pruneLogsNow(directory, name, days);
        g_logger = makeLogger(true, &fileOpened);
        g_fileLogging = fileOpened;
        startThread = true;
    }
    if (startThread) {
        // Long-running processes (the host can stream for days) must not
        // accumulate files forever. The hourly wake-up re-evaluates the local
        // date, so a process that crosses midnight prunes the expired day.
        std::thread([directory, name, days] {
            for (;;) {
                std::this_thread::sleep_for(std::chrono::hours(1));
                pruneLogsNow(directory, name, days);
            }
        }).detach();
    }
    // Do not echo the user's directory path into regular logs; the component
    // and dated pattern are enough to locate the file.
    info("logging to %s_<date>.log", name.c_str());
    return fileOpened;
}

}  // namespace

std::filesystem::path dir() {
    return baseDir();
}

void init(const char* appName, const std::filesystem::path& dirOverride) {
    initImpl(appName, dirOverride, kDefaultRetentionDays);
}

bool initWithRetention(const char* appName, const std::filesystem::path& dirOverride, int retentionDays) {
    return initImpl(appName, dirOverride, retentionDays);
}

void shutdown() {
    try {
        std::lock_guard lk(g_mutex);
        if (g_logger)
            g_logger->flush();
    } catch (const std::exception&) {
    } catch (...) {
    }
}

int clearAll() {
    std::string name;
    std::filesystem::path directory;
    bool wasFileLogging = false;
    {
        // Drop the file sink first: our own current log file is otherwise
        // locked against deletion on Windows. Console output continues.
        std::lock_guard lk(g_mutex);
        wasFileLogging = g_fileLogging;
        name = g_appName;
        directory = baseDir();
        if (g_fileLogging) {
            g_logger = makeLogger(false);
            g_fileLogging = false;
        }
    }

    int failures = 0;
    if (!name.empty()) {
        std::error_code ec;
        if (std::filesystem::is_directory(directory, ec) && !ec) {
            int removed = 0;
            std::filesystem::directory_iterator it(directory,
                                                   std::filesystem::directory_options::skip_permission_denied, ec);
            const std::filesystem::directory_iterator end;
            while (!ec && it != end) {
                const auto path = it->path();
                it.increment(ec);
                try {
                    if (!isRegularNotLink(path))
                        continue;
                    const std::string fileName = path.filename().string();
                    if (!detail::parseLogFileName(fileName, name))
                        continue;
                    std::error_code removeEc;
                    std::filesystem::remove(path, removeEc);
                    if (removeEc)
                        ++failures;
                    else
                        ++removed;
                } catch (const std::exception&) {
                    ++failures;
                }
            }
        }
    }

    {
        std::lock_guard lk(g_mutex);
        if (wasFileLogging) {
            bool opened = false;
            g_logger = makeLogger(true, &opened);
            g_fileLogging = opened;
        }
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

namespace detail {

bool parseLogFileName(std::string_view name, std::string_view appName, std::chrono::year_month_day* date) {
    constexpr std::string_view suffix = ".log";
    if (appName.empty())
        return false;
    const size_t dateOffset = appName.size() + 1;
    if (name.size() != dateOffset + 10 + suffix.size())
        return false;
    if (name.substr(0, appName.size()) != appName || name[appName.size()] != '_')
        return false;
    if (name.substr(dateOffset + 10) != suffix)
        return false;
    const std::string_view datePart = name.substr(dateOffset, 10);
    if (datePart[4] != '-' || datePart[7] != '-')
        return false;
    int yearNumber = 0, monthNumber = 0, dayNumber = 0;
    if (!parseDigits(datePart.substr(0, 4), yearNumber) || !parseDigits(datePart.substr(5, 2), monthNumber) ||
        !parseDigits(datePart.substr(8, 2), dayNumber))
        return false;
    if (yearNumber < 1 || monthNumber < 1 || monthNumber > 12 || dayNumber < 1 || dayNumber > 31)
        return false;
    const std::chrono::year_month_day parsed{std::chrono::year{yearNumber},
                                             std::chrono::month{static_cast<unsigned>(monthNumber)},
                                             std::chrono::day{static_cast<unsigned>(dayNumber)}};
    if (!parsed.ok())
        return false;
    if (date)
        *date = parsed;
    return true;
}

int pruneLogs(const std::filesystem::path& directory, const std::string& appName, int retentionDays, int year,
              int month, int day) {
    const std::chrono::year_month_day today{std::chrono::year{year}, std::chrono::month{static_cast<unsigned>(month)},
                                            std::chrono::day{static_cast<unsigned>(day)}};
    if (!today.ok())
        return 0;
    return pruneLogsAt(directory, appName, retentionDays, today);
}

}  // namespace detail

}  // namespace remoteflash::log
