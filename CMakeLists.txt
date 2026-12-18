cmake_minimum_required(VERSION 3.24)
# Local builds use the fallback version; release CI sets REMOTEFLASH_RELEASE_VERSION
# instead of rewriting this file.
set(REMOTEFLASH_FALLBACK_VERSION 0.8.1)
set(REMOTEFLASH_PROJECT_VERSION "$ENV{REMOTEFLASH_RELEASE_VERSION}")
string(REGEX REPLACE "^v" "" REMOTEFLASH_PROJECT_VERSION "${REMOTEFLASH_PROJECT_VERSION}")
if(REMOTEFLASH_PROJECT_VERSION STREQUAL "")
  set(REMOTEFLASH_PROJECT_VERSION ${REMOTEFLASH_FALLBACK_VERSION})
elseif(NOT REMOTEFLASH_PROJECT_VERSION MATCHES "^(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)$")
  message(FATAL_ERROR "REMOTEFLASH_RELEASE_VERSION='$ENV{REMOTEFLASH_RELEASE_VERSION}' is not MAJOR.MINOR.PATCH")
endif()

# Tests need Catch2 v3, provided by the manifest's non-default 'tests' feature.
# The vcpkg toolchain runs its manifest install while project() enables CXX, so
# the feature must be derived here (not cached in a preset) to survive any
# configure/reconfigure and to keep tests-off builds free of Catch2.
option(REMOTEFLASH_BUILD_TESTS "Build unit tests" ON)
if(REMOTEFLASH_BUILD_TESTS)
  list(APPEND VCPKG_MANIFEST_FEATURES tests)
  list(REMOVE_DUPLICATES VCPKG_MANIFEST_FEATURES)
endif()

project(remoteflash VERSION ${REMOTEFLASH_PROJECT_VERSION} LANGUAGES CXX)
add_compile_definitions(REMOTEFLASH_VERSION="${PROJECT_VERSION}")

if(APPLE)
  list(APPEND CMAKE_MODULE_PATH "${CMAKE_CURRENT_SOURCE_DIR}/cmake")
  enable_language(OBJCXX)
endif()

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
# The static core/session libraries are linked into the Linux FFI shared object.
if(UNIX AND NOT APPLE)
  set(CMAKE_POSITION_INDEPENDENT_CODE ON)
endif()
set(CMAKE_CXX_EXTENSIONS OFF)

if(MSVC)
  add_compile_options(/W4 /utf-8 /permissive-)
  add_compile_definitions(NOMINMAX WIN32_LEAN_AND_MEAN _CRT_SECURE_NO_WARNINGS)
  # Incremental linking litters the unified output directory with .ilk files.
  add_link_options(/INCREMENTAL:NO)
endif()

# All executables and their runtime DLLs land in one directory so the output
# is directly usable/shippable; debug symbols are kept apart.
set(CMAKE_RUNTIME_OUTPUT_DIRECTORY ${CMAKE_BINARY_DIR}/bin)
# Shared objects (libremoteflash_ffi.so/.dylib) land beside the executables too.
set(CMAKE_LIBRARY_OUTPUT_DIRECTORY ${CMAKE_BINARY_DIR}/bin)
set(CMAKE_PDB_OUTPUT_DIRECTORY ${CMAKE_BINARY_DIR}/symbols)

# Windows and Linux (X11) both ship the host and the desktop client.
if(WIN32 OR (UNIX AND NOT APPLE AND NOT ANDROID))
  set(REMOTEFLASH_DESKTOP_DEFAULT ON)
else()
  set(REMOTEFLASH_DESKTOP_DEFAULT OFF)
endif()
option(REMOTEFLASH_BUILD_HOST "Build the host (controlled side)" ${REMOTEFLASH_DESKTOP_DEFAULT})
# Avalonia client: the native C ABI library the .NET UI loads.
if(APPLE OR REMOTEFLASH_DESKTOP_DEFAULT)
  set(REMOTEFLASH_AVALONIA_FFI_DEFAULT ON)
else()
  set(REMOTEFLASH_AVALONIA_FFI_DEFAULT OFF)
endif()
option(REMOTEFLASH_BUILD_AVALONIA_FFI "Build the Avalonia C ABI library (Windows, macOS, Linux)" ${REMOTEFLASH_AVALONIA_FFI_DEFAULT})

# The C++ forwarder only needs the header-only relay protocol, so it builds
# without the core library and its libsodium dependency - that is what makes
# the small Docker image possible. The .NET master lives in relay/master/ and
# is published by relay/forwarder/CMakeLists.txt.
if(REMOTEFLASH_BUILD_HOST OR REMOTEFLASH_BUILD_TESTS OR REMOTEFLASH_BUILD_AVALONIA_FFI)
  add_subdirectory(core)
  add_subdirectory(session)
endif()

if(REMOTEFLASH_BUILD_HOST OR REMOTEFLASH_BUILD_AVALONIA_FFI)
  add_library(remoteflash_ffmpeg INTERFACE)
  if(WIN32 OR APPLE)
    find_package(FFMPEG CONFIG QUIET)
    if(NOT FFMPEG_FOUND)
      find_package(FFMPEG MODULE REQUIRED)
    endif()
    target_include_directories(remoteflash_ffmpeg SYSTEM INTERFACE ${FFMPEG_INCLUDE_DIRS})
    target_link_directories(remoteflash_ffmpeg INTERFACE ${FFMPEG_LIBRARY_DIRS})
    target_link_libraries(remoteflash_ffmpeg INTERFACE ${FFMPEG_LIBRARIES})
  else()
    # Linux uses the distribution FFmpeg: it already carries VAAPI, NVENC and
    # the x264/x265 software encoders, which vcpkg would have to rebuild.
    find_package(PkgConfig REQUIRED)
    pkg_check_modules(FFMPEG REQUIRED IMPORTED_TARGET libavcodec libavutil libswscale)
    target_link_libraries(remoteflash_ffmpeg INTERFACE PkgConfig::FFMPEG)
    find_package(X11 REQUIRED)
    if(NOT X11_XShm_FOUND OR NOT X11_Xfixes_FOUND OR NOT X11_Xrandr_FOUND OR NOT X11_XTest_FOUND
       OR NOT X11_Xdamage_FOUND)
      message(FATAL_ERROR "the X11 backend needs the XShm, XFixes, XRandR, XTest and XDamage development files")
    endif()
  endif()
endif()

if(REMOTEFLASH_BUILD_AVALONIA_FFI)
  add_subdirectory(avalonia/native)
endif()

if(REMOTEFLASH_BUILD_HOST)
  add_subdirectory(host)
endif()
add_subdirectory(relay/forwarder)
if(REMOTEFLASH_BUILD_TESTS)
  enable_testing()
  add_subdirectory(tests)
endif()
