# Source lists shared by the desktop build (core/, session/) and the Avalonia
# Android NDK build (avalonia/native/android). Paths are relative to the
# repository root; callers prefix them with their own root variable.

set(REMOTEFLASH_CORE_PORTABLE_SOURCES
  core/src/crypto.cpp
  core/src/endpoint.cpp
  core/src/packetizer.cpp
  core/src/reassembler.cpp
  core/src/uv_socket.cpp
  core/src/uv_tcp.cpp
)

# Desktop only: the legacy winsock transport and the spdlog-backed logger.
# Windows also builds the OLE file-clipboard bridge here (the file is empty on
# other platforms); Android provides its own logcat logger and networks
# through UvSocket only.
set(REMOTEFLASH_CORE_DESKTOP_SOURCES
  core/src/udp_socket.cpp
  core/src/log.cpp
  core/src/win_file_clipboard.cpp
)

set(REMOTEFLASH_SESSION_SOURCES
  session/stream_client.h
  session/stream_client.cpp
  session/net_session.h
  session/net_session.cpp
  session/net_transport.cpp
  session/net_app.cpp
  session/net_input.cpp
  session/net_relay.cpp
)

function(remoteflash_prefix_sources out_var root)
  set(prefixed)
  foreach(source IN LISTS ARGN)
    list(APPEND prefixed "${root}/${source}")
  endforeach()
  set(${out_var} "${prefixed}" PARENT_SCOPE)
endfunction()
