#pragma once

#include <chrono>
#include <filesystem>
#include <string>
#include <string_view>

namespace remoteflash::log {

// Process-wide logging on top of spdlog. init() installs two sinks: a console
// sink that prints the bare message (the host's stdout is a machine-readable
// protocol parsed by the control center, so it must stay byte-identical to the
// old printf output) and a daily rotating file sink in dir(). The file name is
// <appName>_yyyy-MM-dd.log in local time and each record contains the local
// timestamp, level and component/source. Embedded newlines are flattened so a
// message can never inject an extra log line.
//
// init() keeps the historical seven-calendar-day retention used by the service
// and other callers. initWithRetention() lets the host and desktop client keep
// 31 calendar days. Pruning only considers regular files named exactly
// <appName>_yyyy-MM-dd.log with a valid calendar date; other files and links
// are left alone. clean-up runs at startup and hourly so a long-running process
// crosses local midnights safely. Logging before init() still reaches the
// console, just without a file copy - this keeps the unit tests readable
// without any setup. dirOverride moves the file sink (and pruning) elsewhere,
// which service mode uses to log into ProgramData.
void init(const char* appName, const std::filesystem::path& dirOverride = {});
bool initWithRetention(const char* appName, const std::filesystem::path& dirOverride, int retentionDays);
void shutdown();

// printf-style. A trailing newline in the format string is fine and stripped
// internally; the sinks terminate each record themselves.
void debug(const char* fmt, ...);
void info(const char* fmt, ...);
void warn(const char* fmt, ...);
void error(const char* fmt, ...);

// Console-only machine/status channel. Neither function touches the file sink;
// event lines are the control-center protocol, consoleOnly is for secrets.
inline constexpr const char* kEventPrefix = "@event ";
void consoleOnly(const char* fmt, ...);
void event(const char* name, const char* value = nullptr);

// %APPDATA%/remoteflash/logs on Windows, $XDG_CONFIG_HOME/remoteflash/logs
// (or ~/.config) elsewhere.
std::filesystem::path dir();

// Deletes this component's dated log files in dir(). Other components' files,
// unrelated files and links are left alone. Files currently held open by a
// running process cannot be removed on Windows; the calling process drops and
// recreates its own file sink first so at least its own history always goes.
// Returns the number of files that could not be deleted.
int clearAll();

namespace detail {
// Exact <appName>_yyyy-MM-dd.log match with a real calendar date. Used by
// pruning and covered directly by the native log unit test.
bool parseLogFileName(std::string_view name, std::string_view appName, std::chrono::year_month_day* date = nullptr);

// Prunes matching regular files older than retentionDays calendar days
// inclusive of the supplied local date. Returns the number of files removed.
int pruneLogs(const std::filesystem::path& directory, const std::string& appName, int retentionDays, int year,
              int month, int day);
}  // namespace detail

}  // namespace remoteflash::log
