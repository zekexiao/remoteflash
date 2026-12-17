#include <chrono>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <sstream>
#include <string>

#include "remoteflash/log.h"

namespace fs = std::filesystem;
using namespace remoteflash;

static int g_failures = 0;

#define CHECK(...)                                                             \
    do {                                                                       \
        if (!(__VA_ARGS__)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #__VA_ARGS__); \
            ++g_failures;                                                      \
        }                                                                      \
    } while (0)

static void writeFile(const fs::path& path, const std::string& text = "x") {
    std::ofstream out(path, std::ios::binary);
    out << text;
}

static std::string readFile(const fs::path& path) {
    std::ifstream in(path, std::ios::binary);
    std::ostringstream out;
    out << in.rdbuf();
    return out.str();
}

static void testNames() {
    std::chrono::year_month_day date{};
    CHECK(log::detail::parseLogFileName("host_2026-12-17.log", "host", &date));
    CHECK(date == std::chrono::year_month_day{std::chrono::year{2026}, std::chrono::month{12}, std::chrono::day{17}});
    CHECK(log::detail::parseLogFileName("client_2024-02-29.log", "client"));
    CHECK(!log::detail::parseLogFileName("client_2023-02-29.log", "client"));
    CHECK(!log::detail::parseLogFileName("host_2026-2-8.log", "host"));
    CHECK(!log::detail::parseLogFileName("host_2026-13-08.log", "host"));
    CHECK(!log::detail::parseLogFileName("host_9999-99-99.log", "host"));
    CHECK(!log::detail::parseLogFileName("service_2026-12-08.log", "host"));
    CHECK(!log::detail::parseLogFileName("host_2026-12-08.log.bak", "host"));
    CHECK(!log::detail::parseLogFileName("HOST_2026-12-08.log", "host"));
    CHECK(!log::detail::parseLogFileName("host_2026-12-08.log", ""));
}

static void testRetentionAndFiltering(const fs::path& root) {
    const auto dir = root / "host";
    fs::create_directories(dir);
    // 31 calendar days inclusive of 2026-12-17: cutoff is 2026-11-17.
    writeFile(dir / "host_2026-11-16.log");
    writeFile(dir / "host_2026-11-17.log");
    writeFile(dir / "host_2026-12-17.log");
    writeFile(dir / "host_2027-01-05.log");  // future date: keep
    writeFile(dir / "host_2026-02-30.log");  // invalid calendar date: keep
    writeFile(dir / "client_2026-11-16.log");  // other component: keep
    writeFile(dir / "host_2026-11-16.log.bak");  // wrong suffix: keep
    fs::create_directory(dir / "host_2020-01-01.log");  // directory matching name: keep
    const auto target = root / "host_link_target";
    writeFile(target);
    const auto link = dir / "host_2020-01-02.log";
    std::error_code linkEc;
    fs::create_symlink(target, link, linkEc);
    const bool madeLink = !linkEc;

    const int removed = log::detail::pruneLogs(dir, "host", 31, 2026, 12, 17);
    CHECK(removed == 1);
    CHECK(!fs::exists(dir / "host_2026-11-16.log"));
    CHECK(fs::exists(dir / "host_2026-11-17.log"));
    CHECK(fs::exists(dir / "host_2026-12-17.log"));
    CHECK(fs::exists(dir / "host_2027-01-05.log"));
    CHECK(fs::exists(dir / "host_2026-02-30.log"));
    CHECK(fs::exists(dir / "client_2026-11-16.log"));
    CHECK(fs::exists(dir / "host_2026-11-16.log.bak"));
    CHECK(fs::is_directory(dir / "host_2020-01-01.log"));
    if (madeLink) {
        CHECK(fs::is_symlink(fs::symlink_status(link)));
        CHECK(fs::exists(target));
    }

    // Service keeps its historical seven calendar days (today + previous 6).
    const auto serviceDir = root / "service";
    fs::create_directories(serviceDir);
    writeFile(serviceDir / "service_2026-12-10.log");
    writeFile(serviceDir / "service_2026-12-11.log");
    writeFile(serviceDir / "host_2026-12-10.log");  // belongs to the host component
    const int serviceRemoved = log::detail::pruneLogs(serviceDir, "service", 7, 2026, 12, 17);
    CHECK(serviceRemoved == 1);
    CHECK(!fs::exists(serviceDir / "service_2026-12-10.log"));
    CHECK(fs::exists(serviceDir / "service_2026-12-11.log"));
    CHECK(fs::exists(serviceDir / "host_2026-12-10.log"));

    CHECK(log::detail::pruneLogs(root / "missing", "host", 31, 2026, 12, 17) == 0);
    CHECK(log::detail::pruneLogs(dir, "host", 31, 2026, 13, 1) == 0);
}

static void testInitFormatAndClear(const fs::path& root) {
    const auto dir = root / "live";
    fs::create_directories(dir);
    writeFile(dir / "host_2000-01-01.log");
    writeFile(dir / "client_2000-01-01.log");
    fs::create_directory(dir / "host_2000-01-02.log");
    CHECK(log::initWithRetention("host", dir, 31));
    CHECK(!fs::exists(dir / "host_2000-01-01.log"));
    CHECK(fs::exists(dir / "client_2000-01-01.log"));
    CHECK(fs::is_directory(dir / "host_2000-01-02.log"));

    log::info("alpha\nbeta\r\ngamma %s\n", "value");
    std::string content;
    std::error_code ec;
    for (const auto& entry : fs::directory_iterator(dir, ec)) {
        std::error_code statusEc;
        if (fs::symlink_status(entry.path(), statusEc).type() != fs::file_type::regular || statusEc)
            continue;
        std::chrono::year_month_day date{};
        if (log::detail::parseLogFileName(entry.path().filename().string(), "host", &date))
            content += readFile(entry.path());
    }
    CHECK(content.find("] [info] [host] ") != std::string::npos);
    CHECK(content.find("alpha beta gamma value") != std::string::npos);
    CHECK(content.find("] beta") == std::string::npos);
    // Every record remains one decorated line.
    std::istringstream lines(content);
    std::string line;
    int lineCount = 0;
    while (std::getline(lines, line)) {
        if (line.empty())
            continue;
        ++lineCount;
        CHECK(!line.empty() && line.front() == '[');
    }
    CHECK(lineCount >= 2);

    writeFile(dir / "host_2000-01-03.log");
    CHECK(log::clearAll() == 0);
    CHECK(!fs::exists(dir / "host_2000-01-03.log"));
    CHECK(fs::exists(dir / "client_2000-01-01.log"));
    CHECK(fs::is_directory(dir / "host_2000-01-02.log"));
    log::shutdown();
}

int main() {
    const auto root =
        fs::temp_directory_path() /
        ("remoteflash_log_tests_" + std::to_string(std::chrono::steady_clock::now().time_since_epoch().count()));
    std::error_code ec;
    fs::create_directories(root, ec);
    if (ec) {
        std::printf("FAIL could not create temp dir: %s\n", ec.message().c_str());
        return 1;
    }
    testNames();
    testRetentionAndFiltering(root);
    testInitFormatAndClear(root);
    if (g_failures == 0)
        std::printf("remoteflash_log_tests: PASS\n");
    fs::remove_all(root, ec);
    return g_failures == 0 ? 0 : 1;
}
