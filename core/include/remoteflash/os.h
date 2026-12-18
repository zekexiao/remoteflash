#pragma once

// Platform selection for C and C++ sources. Exactly one RF_OS_* macro is
// defined on recognized targets; unknown platforms define none so callers
// keep their existing fallback branch.
#if defined(__ANDROID__)
#define RF_OS_ANDROID 1
#elif defined(_WIN32)
#define RF_OS_WINDOWS 1
#elif defined(__APPLE__)
#define RF_OS_MACOS 1
#elif defined(__linux__)
#define RF_OS_LINUX 1
#endif
