cmake_minimum_required(VERSION 3.24)
project(NRemoteNative LANGUAGES C CXX)
include(cmake/Dependencies.cmake)
if(WIN32)
  add_subdirectory(src/NRemote.Native)
elseif(APPLE)
  enable_language(OBJCXX)
  add_subdirectory(src/NRemote.Mac.Native)
else()
  message(FATAL_ERROR "NRemote currently supports Windows and macOS.")
endif()

# Synthetic audio transport verification; does not access an audio device.
add_executable(NRemote.AudioProbe EXCLUDE_FROM_ALL
  tests/NRemote.Media.Native.Tests/AudioProbe.cpp
  src/NRemote.Media/Audio/AudioStream.cpp
  src/NRemote.Media/Transport/RtcPeer.cpp)
target_compile_features(NRemote.AudioProbe PRIVATE cxx_std_20)
target_link_libraries(NRemote.AudioProbe PRIVATE opus datachannel)
if(WIN32)
  target_compile_definitions(NRemote.AudioProbe PRIVATE NOMINMAX WIN32_LEAN_AND_MEAN)
  add_custom_command(TARGET NRemote.AudioProbe POST_BUILD
    COMMAND ${CMAKE_COMMAND} -E copy_if_different $<TARGET_FILE:datachannel> $<TARGET_FILE_DIR:NRemote.AudioProbe>)
endif()
set_target_properties(NRemote.AudioProbe PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_SOURCE_DIR}/artifacts/tests")

# Portable timing primitives: no capture, codec or network access.
add_executable(NRemote.TransportTimingProbe EXCLUDE_FROM_ALL tests/NRemote.Media.Native.Tests/TransportTimingProbe.cpp)
target_compile_features(NRemote.TransportTimingProbe PRIVATE cxx_std_20)
set_target_properties(NRemote.TransportTimingProbe PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_SOURCE_DIR}/artifacts/tests")
