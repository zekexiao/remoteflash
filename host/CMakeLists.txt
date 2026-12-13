if(WIN32)
  # Media backend: capture, pixel conversion and hardware encoding. Kept as a
  # separate target so host orchestration never includes vendor/FFmpeg headers.
  add_library(remoteflash_windows_media STATIC
    media/d3d11_video_converter.cpp
    media/dxgi_frame_source.cpp
    media/ffmpeg_encoder.cpp
    media/windows_media.cpp
  )
  target_include_directories(remoteflash_windows_media
    PUBLIC ${CMAKE_CURRENT_SOURCE_DIR}
    PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/media
  )
  target_link_libraries(remoteflash_windows_media
    PUBLIC remoteflash_core
    PRIVATE d3d11 dxgi dxguid windowsapp remoteflash_ffmpeg
  )
  target_compile_features(remoteflash_windows_media PUBLIC cxx_std_20)
endif()

add_executable(remoteflash_host
  main.cpp
  host_network.cpp
  host_transport.cpp
  host_app.cpp
  host_input.cpp
  input_state.cpp
  host_relay.cpp
  device_id.cpp
  file_receiver.cpp
  file_browser.cpp
  passwords.cpp
)
if(WIN32)
  target_sources(remoteflash_host PRIVATE
    platform_win.cpp
    virtual_display.cpp
    input_inject.cpp
    cursor_shape.cpp
    clipboard_sync.cpp
    desktop.cpp
    resources.rc
  )
  # Documented processor-group APIs used by the system-status worker.
  target_compile_definitions(remoteflash_host PRIVATE _WIN32_WINNT=0x0A00)
  # rc.exe does not report its #include/inline files, so teach the build that
  # resources.rc depends on the icon it embeds.
  set_source_files_properties(resources.rc PROPERTIES
    OBJECT_DEPENDS "${CMAKE_CURRENT_SOURCE_DIR}/appicon.ico")
  target_link_libraries(remoteflash_host PRIVATE remoteflash_core remoteflash_ffmpeg remoteflash_windows_media
                        winmm ole32 wtsapi32 windowscodecs dxgi xmllite shlwapi advapi32)
else()
  # X11 backend: XShm capture, XTest input, CLIPBOARD selection, XFixes cursor.
  # Wayland sessions are not supported yet (see TODO.md).
  target_sources(remoteflash_host PRIVATE
    linux/platform_linux.cpp
    linux/input_x11.cpp
    linux/cursor_x11.cpp
    linux/clipboard_x11.cpp
    linux/desktop_linux.cpp
    media/linux/x11_media.cpp
  )
  target_include_directories(remoteflash_host PRIVATE ${CMAKE_CURRENT_SOURCE_DIR} ${CMAKE_CURRENT_SOURCE_DIR}/media
                             ${CMAKE_CURRENT_SOURCE_DIR}/linux)
  find_package(Threads REQUIRED)
  target_link_libraries(remoteflash_host PRIVATE remoteflash_core remoteflash_ffmpeg X11::X11 X11::Xext X11::Xtst
                        X11::Xfixes X11::Xrandr X11::Xdamage Threads::Threads)
endif()
target_include_directories(remoteflash_host PRIVATE ${CMAKE_SOURCE_DIR}/host/common)

if(WIN32)
  add_subdirectory(service)
endif()
