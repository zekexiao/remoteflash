# Desktop C ABI library consumed by the Avalonia desktop head. It reuses the
# shared session/core sources; the platform half owns the video pipeline:
# Windows decodes with D3D11VA into a child HWND, Linux decodes with FFmpeg
# (VAAPI or software) and presents into an X11 child window.
if(WIN32)
  add_library(remoteflash_avalonia_ffi SHARED
    win/rf_ffi_win.cpp
    win/d3d11_video_renderer.h win/d3d11_video_renderer.cpp
    win/keyboard_hook.h win/keyboard_hook.cpp
    win/decoder/desktop_decoder.h
    win/decoder/desktop_decoder.cpp
    win/decoder/video_decoder.h
    win/decoder/video_decoder.cpp
  )
  target_include_directories(remoteflash_avalonia_ffi PRIVATE
    ${CMAKE_CURRENT_SOURCE_DIR}/win
    ${CMAKE_CURRENT_SOURCE_DIR}/win/decoder
  )
  target_link_libraries(remoteflash_avalonia_ffi PRIVATE
    remoteflash_session
    remoteflash_ffmpeg
    d3d11
    d3d10
    d3dcompiler
    dxgi
  )
elseif(UNIX AND NOT APPLE AND NOT ANDROID)
  add_library(remoteflash_avalonia_ffi SHARED
    common/cursor_overlay.h common/cursor_overlay.cpp
    linux/rf_ffi_linux.cpp
    linux/linux_decoder.h linux/linux_decoder.cpp
    linux/x11_video_renderer.h linux/x11_video_renderer.cpp
    linux/x11_keyboard.h linux/x11_keyboard.cpp
  )
  target_include_directories(remoteflash_avalonia_ffi PRIVATE
    ${CMAKE_CURRENT_SOURCE_DIR}/linux
  )
  target_link_libraries(remoteflash_avalonia_ffi PRIVATE
    remoteflash_session
    remoteflash_ffmpeg
    X11::X11
    X11::Xext
  )
  set_target_properties(remoteflash_avalonia_ffi PROPERTIES
    CXX_VISIBILITY_PRESET hidden
    POSITION_INDEPENDENT_CODE ON
    # Find the bundled libsodium/libuv beside the library in a publish folder.
    BUILD_RPATH "$ORIGIN"
    INSTALL_RPATH "$ORIGIN"
  )
elseif(APPLE)
  add_library(remoteflash_avalonia_ffi SHARED
    mac/rf_ffi_mac.cpp
    mac/mac_decoder.h mac/mac_decoder.cpp
    mac/mac_url.mm
    mac/mac_video_view.mm
  )

  target_include_directories(remoteflash_avalonia_ffi PRIVATE
    ${CMAKE_CURRENT_SOURCE_DIR}/mac
  )

  target_link_libraries(remoteflash_avalonia_ffi PRIVATE
    remoteflash_session
    remoteflash_ffmpeg
    "-framework AppKit"
    "-framework QuartzCore"
    "-framework CoreGraphics"
    "-framework CoreFoundation"
    "-framework CoreMedia"
    "-framework CoreVideo"
    "-framework VideoToolbox"
  )
else()
  message(FATAL_ERROR "avalonia/native builds on Windows, macOS and Linux; Android uses avalonia/native/android")
endif()

target_sources(remoteflash_avalonia_ffi PRIVATE
  common/decode_loop.h common/ffmpeg_decoder.h
  common/rf_ffi_common.cpp common/rf_ffi_session.h
)
target_include_directories(remoteflash_avalonia_ffi PRIVATE include common)

set_target_properties(remoteflash_avalonia_ffi PROPERTIES
  OUTPUT_NAME remoteflash_ffi
  # Keep the shared ABI visible: C# resolves rf_* by name.
  WINDOWS_EXPORT_ALL_SYMBOLS OFF
)
