include(${CMAKE_SOURCE_DIR}/cmake/RemoteflashSodium.cmake)
find_package(spdlog CONFIG REQUIRED)

include(${CMAKE_SOURCE_DIR}/cmake/RemoteflashLibuv.cmake)
include(${CMAKE_SOURCE_DIR}/cmake/RemoteflashSources.cmake)
remoteflash_prefix_sources(remoteflash_core_sources ${CMAKE_SOURCE_DIR}
  ${REMOTEFLASH_CORE_PORTABLE_SOURCES} ${REMOTEFLASH_CORE_DESKTOP_SOURCES})
add_library(remoteflash_core STATIC ${remoteflash_core_sources})
target_include_directories(remoteflash_core PUBLIC include)
target_link_libraries(remoteflash_core PUBLIC unofficial-sodium::sodium spdlog::spdlog remoteflash_libuv)
if(WIN32)
  target_link_libraries(remoteflash_core PUBLIC ws2_32 ole32 shell32)
endif()
