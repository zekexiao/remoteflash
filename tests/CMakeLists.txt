find_package(Catch2 3 CONFIG QUIET)
if(NOT Catch2_FOUND)
  message(FATAL_ERROR "C++ tests need Catch2 v3. Provide a system Catch2 v3 installation, "
                      "or use the vcpkg toolchain (which enables the manifest 'tests' feature "
                      "when REMOTEFLASH_BUILD_TESTS is ON), or configure with "
                      "-DREMOTEFLASH_BUILD_TESTS=OFF.")
endif()
include(Catch)

add_executable(remoteflash_tests core_tests.cpp)
target_link_libraries(remoteflash_tests PRIVATE remoteflash_core Catch2::Catch2WithMain)
# Tests use fixed loopback ports and temp paths; keep each discovered case serial.
catch_discover_tests(remoteflash_tests TEST_PREFIX "remoteflash_tests."
  PROPERTIES RESOURCE_LOCK remoteflash_core_tests)

add_executable(remoteflash_log_tests log_tests.cpp)
target_link_libraries(remoteflash_log_tests PRIVATE remoteflash_core Catch2::Catch2WithMain)
catch_discover_tests(remoteflash_log_tests TEST_PREFIX "remoteflash_log_tests."
  PROPERTIES RESOURCE_LOCK remoteflash_log_tests)

if(TARGET remoteflash_host)
  # Manual CPU benchmark, no desktop or network required.
  add_executable(remoteflash_video_bench EXCLUDE_FROM_ALL video_transport_bench.cpp)
  target_include_directories(remoteflash_video_bench PRIVATE ../host)
  target_link_libraries(remoteflash_video_bench PRIVATE remoteflash_core)
endif()

add_executable(remoteflash_host_state_tests host_state_tests.cpp ../host/input_state.cpp ../host/file_browser.cpp
                                           ../host/file_receiver.cpp ../host/passwords.cpp)
target_include_directories(remoteflash_host_state_tests PRIVATE ../host ../host/common)
target_link_libraries(remoteflash_host_state_tests PRIVATE remoteflash_core Catch2::Catch2WithMain)
if(WIN32)
  # The file browser impersonates the console user of the session.
  target_link_libraries(remoteflash_host_state_tests PRIVATE wtsapi32)
endif()
catch_discover_tests(remoteflash_host_state_tests TEST_PREFIX "remoteflash_host_state_tests."
  PROPERTIES RESOURCE_LOCK remoteflash_host_state_tests)

if(TARGET remoteflash_ffmpeg)
  # Real FFmpeg encode/decode round-trip for the AV1/VP9 host backends and
  # desktop decoders; needs no capture, display or network.
  add_executable(remoteflash_codec_tests codec_roundtrip_test.cpp)
  target_include_directories(remoteflash_codec_tests PRIVATE ../host/media)
  target_link_libraries(remoteflash_codec_tests PRIVATE remoteflash_ffmpeg remoteflash_core Catch2::Catch2WithMain)
  catch_discover_tests(remoteflash_codec_tests TEST_PREFIX "remoteflash_codec_tests.")
endif()

if(WIN32 AND TARGET remoteflash_windows_media)
  # Headless synthetic D3D11 texture read-back for the NV12/AYUV CPU paths;
  # no desktop capture, host process or GUI needed.
  add_executable(remoteflash_d3d11_converter_test d3d11_converter_test.cpp)
  target_include_directories(remoteflash_d3d11_converter_test PRIVATE ../host ../host/media)
  target_link_libraries(remoteflash_d3d11_converter_test PRIVATE remoteflash_windows_media remoteflash_ffmpeg
                                                             remoteflash_core Catch2::Catch2WithMain)
  catch_discover_tests(remoteflash_d3d11_converter_test TEST_PREFIX "remoteflash_d3d11_converter_test.")
endif()

add_executable(remoteflash_service_restart_tests service_restart_tests.cpp)
target_include_directories(remoteflash_service_restart_tests PRIVATE ../host)
target_link_libraries(remoteflash_service_restart_tests PRIVATE Catch2::Catch2WithMain)
catch_discover_tests(remoteflash_service_restart_tests TEST_PREFIX "remoteflash_service_restart_tests.")

add_executable(remoteflash_detail_refresh_test detail_refresh_test.cpp)
target_include_directories(remoteflash_detail_refresh_test PRIVATE ../host)
target_compile_features(remoteflash_detail_refresh_test PRIVATE cxx_std_20)
target_link_libraries(remoteflash_detail_refresh_test PRIVATE Catch2::Catch2WithMain)
catch_discover_tests(remoteflash_detail_refresh_test TEST_PREFIX "remoteflash_detail_refresh_test.")

if(CMAKE_SYSTEM_NAME STREQUAL "Linux" AND TARGET remoteflash_host)
  add_executable(remoteflash_host_scale_test host_scale_test.cpp)
  target_include_directories(remoteflash_host_scale_test PRIVATE ../host/media/linux)
  target_link_libraries(remoteflash_host_scale_test PRIVATE remoteflash_ffmpeg Catch2::Catch2WithMain)
  catch_discover_tests(remoteflash_host_scale_test TEST_PREFIX "remoteflash_host_scale_test.")
endif()

if(CMAKE_SYSTEM_NAME STREQUAL "Linux" AND TARGET remoteflash_avalonia_ffi)
  add_executable(remoteflash_cursor_overlay_test cursor_overlay_test.cpp
    ../avalonia/native/common/cursor_overlay.cpp)
  target_include_directories(remoteflash_cursor_overlay_test PRIVATE ../avalonia/native/common)
  target_link_libraries(remoteflash_cursor_overlay_test PRIVATE remoteflash_core Catch2::Catch2WithMain)
  catch_discover_tests(remoteflash_cursor_overlay_test TEST_PREFIX "remoteflash_cursor_overlay_test.")
endif()

# Manual loopback probe: connects to a running host, waits for activation,
# then reports a network change. Needs a host process and a desktop, so it is
# built but not registered with CTest.
if(TARGET remoteflash_session)
  add_executable(remoteflash_session_probe session_probe.cpp)
  target_include_directories(remoteflash_session_probe PRIVATE ${CMAKE_SOURCE_DIR}/session)
  target_link_libraries(remoteflash_session_probe PRIVATE remoteflash_session)
endif()

# Manual capture-throughput source: presents a full-screen, video-like image at
# the display rate so the host's capture and encode path can be measured end to
# end. Needs a desktop, so it is built but not registered with CTest.
if(WIN32)
  add_executable(remoteflash_video_sim video_sim.cpp)
  target_link_libraries(remoteflash_video_sim PRIVATE d3d11 dxgi d3dcompiler)
endif()

find_package(Python3 COMPONENTS Interpreter QUIET)
if(Python3_Interpreter_FOUND)
  add_test(NAME release_version_test
    COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/release_version_test.py ${CMAKE_COMMAND})
endif()
if(Python3_Interpreter_FOUND AND TARGET remoteflash_forwarder)
  add_test(NAME relay_standalone_e2e
    COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/relay_standalone_e2e.py
            $<TARGET_FILE:remoteflash_forwarder>)
  set_tests_properties(relay_standalone_e2e PROPERTIES TIMEOUT 65)
endif()

if(Python3_Interpreter_FOUND AND TARGET remoteflash_avalonia_ffi)
  if(CMAKE_SYSTEM_NAME STREQUAL "Linux" AND TARGET remoteflash_host)
    find_program(XVFB_RUN xvfb-run)
    find_program(XAUTH xauth)
    find_program(XCLIP xclip)
    if(XVFB_RUN AND XAUTH AND XCLIP)
      add_test(NAME clipboard_x11_e2e
        COMMAND ${XVFB_RUN} -a ${Python3_EXECUTABLE} ${CMAKE_CURRENT_SOURCE_DIR}/clipboard_x11_e2e.py
                $<TARGET_FILE:remoteflash_host> $<TARGET_FILE:remoteflash_avalonia_ffi> ${XCLIP})
      set_tests_properties(clipboard_x11_e2e PROPERTIES TIMEOUT 45)
    endif()
  endif()
  if(CMAKE_SYSTEM_NAME STREQUAL "Linux" AND TARGET remoteflash_forwarder AND TARGET remoteflash_host)
    find_program(XVFB_RUN xvfb-run)
    find_program(XAUTH xauth)
    if(XVFB_RUN AND XAUTH)
      add_test(NAME standalone_host_trust_e2e
        COMMAND ${XVFB_RUN} -a ${Python3_EXECUTABLE}
                ${CMAKE_CURRENT_SOURCE_DIR}/standalone_host_trust_e2e.py $<TARGET_FILE:remoteflash_forwarder>
                $<TARGET_FILE:remoteflash_host> $<TARGET_FILE:remoteflash_avalonia_ffi> ${PROJECT_VERSION})
      set_tests_properties(standalone_host_trust_e2e PROPERTIES TIMEOUT 40)
    endif()
  endif()
  add_test(NAME native_ffi_lifecycle
    COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/native_ffi_lifecycle.py
            $<TARGET_FILE:remoteflash_avalonia_ffi>)
  add_test(NAME relay_proxy_retry
    COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/relay_proxy_retry.py
            $<TARGET_FILE:remoteflash_avalonia_ffi>)
  set_tests_properties(relay_proxy_retry PROPERTIES TIMEOUT 15)

  # Connection/input acceptance scripts start real hosts (screen capture) and
  # exercise the FFI loopback, so they are opt-in like the file browser test.
  option(REMOTEFLASH_CONNECTION_E2E "Register connection/input loopback end-to-end tests" OFF)
  if(REMOTEFLASH_CONNECTION_E2E AND TARGET remoteflash_host AND TARGET remoteflash_avalonia_ffi)
    add_test(NAME direct_host_key_e2e
      COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/direct_host_key_e2e.py
              $<TARGET_FILE:remoteflash_host> $<TARGET_FILE:remoteflash_avalonia_ffi>)
    set_tests_properties(direct_host_key_e2e PROPERTIES RESOURCE_LOCK desktop_e2e TIMEOUT 90)
    add_test(NAME connection_recovery_e2e
      COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/connection_recovery_e2e.py
              $<TARGET_FILE:remoteflash_host> $<TARGET_FILE:remoteflash_avalonia_ffi>)
    set_tests_properties(connection_recovery_e2e PROPERTIES RESOURCE_LOCK desktop_e2e TIMEOUT 120)
    if(WIN32)
      add_test(NAME clipboard_win_e2e
        COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/clipboard_win_e2e.py
                $<TARGET_FILE:remoteflash_host> $<TARGET_FILE:remoteflash_avalonia_ffi>)
      set_tests_properties(clipboard_win_e2e PROPERTIES RESOURCE_LOCK desktop_e2e TIMEOUT 90)
    endif()
    if(TARGET remoteflash_forwarder)
      add_test(NAME path_switch_e2e
        COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/path_switch_e2e.py
                $<TARGET_FILE_DIR:remoteflash_host> $<TARGET_FILE:remoteflash_avalonia_ffi>)
      set_tests_properties(path_switch_e2e PROPERTIES RESOURCE_LOCK desktop_e2e TIMEOUT 120)
    endif()
  endif()

  # Loopback file browser end-to-end. The host captures the screen, so the test
  # needs a desktop session and is opt-in instead of part of the default run.
  option(REMOTEFLASH_FILE_BROWSER_E2E "Register the file browser loopback end-to-end test" OFF)
  if(REMOTEFLASH_FILE_BROWSER_E2E AND TARGET remoteflash_host)
    add_test(NAME file_browser_e2e
      COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/file_browser_e2e.py
              $<TARGET_FILE_DIR:remoteflash_host>)
    set_tests_properties(file_browser_e2e PROPERTIES TIMEOUT 300)
    if(TARGET remoteflash_master AND TARGET remoteflash_forwarder)
      add_test(NAME file_admission_host_e2e
        COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/file_admission_host_e2e.py
                $<TARGET_FILE_DIR:remoteflash_host>)
      set_tests_properties(file_admission_host_e2e PROPERTIES
        RESOURCE_LOCK enterprise_test_database SKIP_RETURN_CODE 77 TIMEOUT 180)
    endif()
  endif()
endif()

# Relay fixtures share a database when REMOTEFLASH_TEST_POSTGRES is set.
if(Python3_Interpreter_FOUND AND TARGET remoteflash_master AND TARGET remoteflash_forwarder)
  add_test(NAME relay_tcp_e2e
    COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/relay_tcp_e2e.py
            $<TARGET_FILE_DIR:remoteflash_forwarder>)
  set_tests_properties(relay_tcp_e2e PROPERTIES RESOURCE_LOCK enterprise_test_database
    SKIP_RETURN_CODE 77 TIMEOUT 90)
  add_test(NAME relay_udp_credit_e2e
    COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/relay_udp_credit_e2e.py
            $<TARGET_FILE_DIR:remoteflash_forwarder>)
  set_tests_properties(relay_udp_credit_e2e PROPERTIES RESOURCE_LOCK enterprise_test_database
    SKIP_RETURN_CODE 77 TIMEOUT 60)
  add_test(NAME forwarder_scheduling_e2e
    COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/forwarder_scheduling_e2e.py
            $<TARGET_FILE_DIR:remoteflash_forwarder>)
  set_tests_properties(forwarder_scheduling_e2e PROPERTIES RESOURCE_LOCK enterprise_test_database
    SKIP_RETURN_CODE 77 TIMEOUT 90)
  add_test(NAME enterprise_admission_e2e
    COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/enterprise_admission_e2e.py
            $<TARGET_FILE_DIR:remoteflash_forwarder>)
  set_tests_properties(enterprise_admission_e2e PROPERTIES RESOURCE_LOCK enterprise_test_database SKIP_RETURN_CODE 77 TIMEOUT 45)
  add_test(NAME enterprise_oidc_e2e
    COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/enterprise_oidc_e2e.py
            $<TARGET_FILE_DIR:remoteflash_forwarder>)
  set_tests_properties(enterprise_oidc_e2e PROPERTIES RESOURCE_LOCK enterprise_test_database SKIP_RETURN_CODE 77 TIMEOUT 45)
  if(CMAKE_SYSTEM_NAME STREQUAL "Linux" AND XVFB_RUN AND XAUTH AND TARGET remoteflash_host AND TARGET remoteflash_avalonia_ffi)
    add_test(NAME enterprise_session_grant_e2e
      COMMAND ${XVFB_RUN} -a ${Python3_EXECUTABLE} ${CMAKE_CURRENT_SOURCE_DIR}/enterprise_oidc_e2e.py
              $<TARGET_FILE_DIR:remoteflash_forwarder> $<TARGET_FILE:remoteflash_avalonia_ffi>)
    set_tests_properties(enterprise_session_grant_e2e PROPERTIES RESOURCE_LOCK enterprise_test_database
      SKIP_RETURN_CODE 77 TIMEOUT 80)
  endif()
  add_test(NAME admin_e2e
    COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/admin_e2e.py
            $<TARGET_FILE_DIR:remoteflash_forwarder>)
  set_tests_properties(admin_e2e PROPERTIES RESOURCE_LOCK enterprise_test_database SKIP_RETURN_CODE 77 TIMEOUT 90)
  add_test(NAME account_sync_e2e
    COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/account_sync_e2e.py
            $<TARGET_FILE_DIR:remoteflash_forwarder>)
  set_tests_properties(account_sync_e2e PROPERTIES RESOURCE_LOCK enterprise_test_database SKIP_RETURN_CODE 77 TIMEOUT 60)
  add_test(NAME resource_policy_e2e
    COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/resource_policy_e2e.py
            $<TARGET_FILE_DIR:remoteflash_forwarder>)
  set_tests_properties(resource_policy_e2e PROPERTIES RESOURCE_LOCK enterprise_test_database SKIP_RETURN_CODE 77 TIMEOUT 90)
  add_test(NAME file_admission_e2e
    COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/file_admission_e2e.py
            $<TARGET_FILE_DIR:remoteflash_forwarder>)
  set_tests_properties(file_admission_e2e PROPERTIES RESOURCE_LOCK enterprise_test_database SKIP_RETURN_CODE 77 TIMEOUT 60)
  add_test(NAME postgres_standby_e2e
    COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/postgres_standby_e2e.py
            $<TARGET_FILE_DIR:remoteflash_forwarder>)
  set_tests_properties(postgres_standby_e2e PROPERTIES RESOURCE_LOCK enterprise_test_database SKIP_RETURN_CODE 77 TIMEOUT 60)
  if(TARGET remoteflash_avalonia_ffi)
    add_test(NAME relay_host_unavailable
      COMMAND Python3::Interpreter ${CMAKE_CURRENT_SOURCE_DIR}/relay_host_unavailable.py
              $<TARGET_FILE_DIR:remoteflash_forwarder> $<TARGET_FILE:remoteflash_avalonia_ffi>)
    set_tests_properties(relay_host_unavailable PROPERTIES RESOURCE_LOCK enterprise_test_database
      SKIP_RETURN_CODE 77 TIMEOUT 60)
  endif()
endif()

if(DOTNET_EXECUTABLE)
  # remoteflash_master is a framework-dependent apphost. It may only be
  # reachable through a PATH shim, and a self-contained client publish in bin
  # must not be mistaken for its runtime; pass the SDK's runtime root to every
  # end-to-end test that starts the master.
  execute_process(COMMAND "${DOTNET_EXECUTABLE}" --list-runtimes
                  OUTPUT_VARIABLE REMOTEFLASH_DOTNET_RUNTIMES
                  ERROR_QUIET OUTPUT_STRIP_TRAILING_WHITESPACE)
  if(REMOTEFLASH_DOTNET_RUNTIMES MATCHES "\\[([^]]+)[/\\\\]shared[/\\\\]")
    set(REMOTEFLASH_DOTNET_ROOT "${CMAKE_MATCH_1}")
    foreach(_test relay_tcp_e2e relay_udp_credit_e2e forwarder_scheduling_e2e enterprise_admission_e2e enterprise_oidc_e2e enterprise_session_grant_e2e admin_e2e account_sync_e2e resource_policy_e2e file_admission_e2e file_admission_host_e2e postgres_standby_e2e relay_host_unavailable)
      if(TEST ${_test})
        set_tests_properties(${_test} PROPERTIES
          ENVIRONMENT "DOTNET_ROOT=${REMOTEFLASH_DOTNET_ROOT}")
      endif()
    endforeach()
  endif()

  add_test(NAME relay_master_unit
    COMMAND ${REMOTEFLASH_DOTNET_ENV} ${DOTNET_EXECUTABLE} test
            tests/RemoteflashMaster.Tests/RemoteflashMaster.Tests.csproj
            -c Release --nologo
    WORKING_DIRECTORY ${CMAKE_SOURCE_DIR}/relay/master)
  set_tests_properties(relay_master_unit PROPERTIES TIMEOUT 600)
endif()
