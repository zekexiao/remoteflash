#include <cstdint>
#include <cstdio>
#include <string>

#include "common/secure_attention.h"
#include "common/service_protocol.h"

using namespace remoteflash::service;

namespace {

int failures = 0;

#define CHECK(cond)                                                     \
    do {                                                                \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++failures;                                                 \
        }                                                               \
    } while (0)

bool isRetryExitEvent(const std::string& event) {
    return event.starts_with("exited ") && event.ends_with(" retrying");
}

void testConsoleSessionValidity() {
    CHECK(!consoleSessionValid(kInvalidConsoleSession));
    CHECK(consoleSessionValid(0));
    CHECK(consoleSessionValid(1));
    CHECK(consoleSessionValid(0xFFFFFFFEu));
}

void testRestartPromiseRequiresEveryCondition() {
    const HostExitDecision allTrue{
        .retryScheduled = true,
        .wanted = true,
        .consoleSessionValid = true,
        .consoleUnchanged = true,
        .hasClientInSession = true,
    };
    CHECK(hostExitPromisesRestart(allTrue));

    // Every one of the five conditions must hold on its own.
    HostExitDecision decision = allTrue;
    decision.retryScheduled = false;
    CHECK(!hostExitPromisesRestart(decision));

    decision = allTrue;
    decision.wanted = false;
    CHECK(!hostExitPromisesRestart(decision));

    decision = allTrue;
    decision.consoleSessionValid = false;  // no valid active console session
    CHECK(!hostExitPromisesRestart(decision));

    decision = allTrue;
    decision.consoleUnchanged = false;  // console moved to another session
    CHECK(!hostExitPromisesRestart(decision));

    decision = allTrue;
    decision.hasClientInSession = false;  // no control center on that console
    CHECK(!hostExitPromisesRestart(decision));

    // Exhaust all 32 combinations: only the all-true case promises a restart.
    for (unsigned mask = 0; mask < 32; ++mask) {
        const HostExitDecision bits{
            .retryScheduled = (mask & 1u) != 0,
            .wanted = (mask & 2u) != 0,
            .consoleSessionValid = (mask & 4u) != 0,
            .consoleUnchanged = (mask & 8u) != 0,
            .hasClientInSession = (mask & 16u) != 0,
        };
        CHECK(hostExitPromisesRestart(bits) == (mask == 31u));
    }

    // Default-constructed decision never promises a restart.
    CHECK(!hostExitPromisesRestart(HostExitDecision{}));
}

void testExitEventTextKeepsExitCode() {
    CHECK(hostExitEvent(true, 0) == "exited 0 retrying");
    CHECK(hostExitEvent(true, 46) == "exited 46 retrying");
    CHECK(hostExitEvent(true, 3221225477u) == "exited 3221225477 retrying");
    CHECK(hostExitEvent(true, 0xFFFFFFFFu) == "exited 4294967295 retrying");

    // A non-promising exit never carries the retry suffix or a bare exited code.
    CHECK(hostExitEvent(false, 0) == "stopped");
    CHECK(hostExitEvent(false, 46) == "stopped");
    CHECK(hostExitEvent(false, 3221225477u) == "stopped");
    CHECK(hostExitEvent(false, 0xFFFFFFFFu) == "stopped");
}

void testEventTextMatchesConsumerBoundary() {
    for (std::uint32_t code : {0u, 1u, 255u, 3221225477u, 0xFFFFFFFFu}) {
        const std::string retrying = hostExitEvent(true, code);
        CHECK(isRetryExitEvent(retrying));
        CHECK(retrying == std::string("exited ") + std::to_string(code) + " retrying");

        const std::string stopped = hostExitEvent(false, code);
        CHECK(!isRetryExitEvent(stopped));
        CHECK(stopped == "stopped");

        // An older service's bare `exited <code>` is deliberately not a retry
        // event: consumers must treat it as a neutral exit.
        const std::string bare = "exited " + std::to_string(code);
        CHECK(!isRetryExitEvent(bare));
    }
    CHECK(!isRetryExitEvent("exited "));
    CHECK(!isRetryExitEvent("exited 1 retrying extra"));
    CHECK(!isRetryExitEvent("retrying exited 1"));
}

void testSecureAttentionDecision() {
    using namespace remoteflash::host;
    // SoftwareSASGeneration: 0 none, 1 services, 2 Ease of Access, 3 both.
    CHECK(!softwareSasPolicyAllowsServices(0));
    CHECK(softwareSasPolicyAllowsServices(1));
    CHECK(!softwareSasPolicyAllowsServices(2));
    CHECK(softwareSasPolicyAllowsServices(3));
    CHECK(!softwareSasPolicyAllowsServices(4));

    CHECK(secureAttentionAvailable(true, true, true));
    CHECK(!secureAttentionAvailable(false, true, true));
    CHECK(!secureAttentionAvailable(true, false, true));
    CHECK(!secureAttentionAvailable(true, true, false));
}

}  // namespace

int main() {
    testConsoleSessionValidity();
    testRestartPromiseRequiresEveryCondition();
    testExitEventTextKeepsExitCode();
    testEventTextMatchesConsumerBoundary();
    testSecureAttentionDecision();
    return failures ? 1 : 0;
}
