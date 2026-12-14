include(${CMAKE_SOURCE_DIR}/cmake/RemoteflashLibuv.cmake)

include(${CMAKE_SOURCE_DIR}/cmake/RemoteflashSodium.cmake)

# Shared kernel: libuv socket glue used by the forwarder.
add_library(remoteflash_relay_common STATIC common.h common.cpp)
target_include_directories(remoteflash_relay_common PUBLIC ${CMAKE_SOURCE_DIR}/core/include ${CMAKE_CURRENT_SOURCE_DIR})
target_link_libraries(remoteflash_relay_common PUBLIC remoteflash_libuv unofficial-sodium::sodium)
if(WIN32)
  target_link_libraries(remoteflash_relay_common PUBLIC ws2_32)
endif()

# The discovery/rendezvous daemon is the .NET service in relay/master/. Publish
# it into bin/master rather than next to the forwarder: the Windows client is a
# self-contained publish whose hostfxr/coreclr must not be picked up by this
# framework-dependent apphost. Set REMOTEFLASH_BUILD_MASTER=OFF for a C++-only
# forwarder build (for example the C++ stage of the relay Docker image).
option(REMOTEFLASH_BUILD_MASTER "Build the .NET master daemon" ON)
if(REMOTEFLASH_BUILD_MASTER)
  include(${CMAKE_SOURCE_DIR}/cmake/RemoteflashDotnet.cmake)
  file(GLOB REMOTEFLASH_MASTER_SOURCES CONFIGURE_DEPENDS
    ${CMAKE_SOURCE_DIR}/relay/master/*.cs
    ${CMAKE_SOURCE_DIR}/relay/master/Http/*.cs
    ${CMAKE_SOURCE_DIR}/relay/master/Resources/*.cs
    ${CMAKE_SOURCE_DIR}/relay/master/Plans/*.cs
    ${CMAKE_SOURCE_DIR}/relay/master/Properties/*.cs
  )
  list(APPEND REMOTEFLASH_MASTER_SOURCES
    ${CMAKE_SOURCE_DIR}/relay/master/RemoteflashMaster.csproj
    ${CMAKE_SOURCE_DIR}/relay/master/admin.html
    ${CMAKE_SOURCE_DIR}/global.json
  )
  # The custom command must depend on every file dotnet publish embeds;
  # otherwise a .cs-only edit is reported as "no work to do" and tests run
  # against a stale master.
  file(GLOB REMOTEFLASH_MASTER_CODE CONFIGURE_DEPENDS
    ${CMAKE_SOURCE_DIR}/relay/master/*.cs
    ${CMAKE_SOURCE_DIR}/relay/master/Http/*.cs
    ${CMAKE_SOURCE_DIR}/relay/master/*.js
    ${CMAKE_SOURCE_DIR}/relay/master/*.css
    ${CMAKE_SOURCE_DIR}/relay/master/*.html
  )
  list(APPEND REMOTEFLASH_MASTER_SOURCES ${REMOTEFLASH_MASTER_CODE})
  set(REMOTEFLASH_MASTER_OUTPUT_DIR ${CMAKE_RUNTIME_OUTPUT_DIRECTORY}/master)
  set(REMOTEFLASH_MASTER_OUTPUT
    ${REMOTEFLASH_MASTER_OUTPUT_DIR}/remoteflash_master${CMAKE_EXECUTABLE_SUFFIX})
  add_custom_command(
    OUTPUT ${REMOTEFLASH_MASTER_OUTPUT}
    # publish leaves files from an older target framework in place, and the
    # apphost would then load a stale assembly next to the new deps.json.
    COMMAND ${CMAKE_COMMAND} -E rm -rf ${REMOTEFLASH_MASTER_OUTPUT_DIR}
    COMMAND ${REMOTEFLASH_DOTNET_ENV}
            DOTNET_CLI_TELEMETRY_OPTOUT=1
            DOTNET_NOLOGO=1
            ${DOTNET_EXECUTABLE} publish RemoteflashMaster.csproj -c Release
            -o ${REMOTEFLASH_MASTER_OUTPUT_DIR} --nologo
    WORKING_DIRECTORY ${CMAKE_SOURCE_DIR}/relay/master
    DEPENDS ${REMOTEFLASH_MASTER_SOURCES}
    COMMENT "Publishing .NET master (relay/master)"
    VERBATIM
  )
  add_custom_target(remoteflash_master ALL DEPENDS ${REMOTEFLASH_MASTER_OUTPUT})
endif()

# remoteflash_forwarder: pure data plane - token-bound forwarding of opaque datagrams.
# Run as many as bandwidth requires.
add_executable(remoteflash_forwarder forwarder_main.cpp standalone_rendezvous.cpp binding_store.cpp)
target_link_libraries(remoteflash_forwarder PRIVATE remoteflash_relay_common)
if(WIN32)
  target_link_libraries(remoteflash_forwarder PRIVATE advapi32)
endif()
