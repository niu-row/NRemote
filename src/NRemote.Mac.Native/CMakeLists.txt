add_library(NRemote.Mac.Platform SHARED
  Platform/Platform.mm
  Platform/DisplayModeLease.mm
  Input/InputLease.mm
  Platform/Clipboard.mm
  UI/App.mm
  UI/VideoWindow.mm)
target_compile_features(NRemote.Mac.Platform PRIVATE cxx_std_20)
target_compile_options(NRemote.Mac.Platform PRIVATE -fobjc-arc -Wall -Wextra)
target_link_libraries(NRemote.Mac.Platform PRIVATE
  "-framework AppKit" "-framework Security" "-framework ApplicationServices"
  "-framework CoreGraphics" "-framework QuartzCore" "-framework Metal" "-framework ServiceManagement")

add_library(NRemote.Mac.Media SHARED
  Codec/VideoToolboxCodec.mm
  Media/MediaSession.mm
  ../NRemote.Media/Transport/RtcPeer.cpp
  ../NRemote.Media/Audio/AudioStream.cpp
  Audio/AudioOutput.mm)
target_compile_features(NRemote.Mac.Media PRIVATE cxx_std_20)
target_compile_options(NRemote.Mac.Media PRIVATE "$<$<COMPILE_LANGUAGE:OBJCXX>:-fobjc-arc>")
target_link_libraries(NRemote.Mac.Media PRIVATE NRemote.Mac.Platform datachannel opus
  "-framework AppKit" "-framework ScreenCaptureKit" "-framework CoreVideo"
  "-framework CoreMedia" "-framework AudioToolbox" "-framework CoreAudio" "-framework VideoToolbox" "-framework CoreImage"
  "-framework QuartzCore" "-framework Metal")
foreach(target NRemote.Mac.Platform NRemote.Mac.Media datachannel)
  set_target_properties(${target} PROPERTIES
    LIBRARY_OUTPUT_DIRECTORY "${CMAKE_SOURCE_DIR}/artifacts/native/$<CONFIG>"
    BUILD_WITH_INSTALL_RPATH TRUE INSTALL_RPATH "@loader_path" INSTALL_NAME_DIR "@rpath")
endforeach()

add_executable(NRemote.Mac.CodecProbe EXCLUDE_FROM_ALL
  Codec/VideoToolboxCodec.mm ../../tests/NRemote.Mac.Native.Tests/CodecProbe.mm)
target_compile_features(NRemote.Mac.CodecProbe PRIVATE cxx_std_20)
target_compile_options(NRemote.Mac.CodecProbe PRIVATE -fobjc-arc)
target_link_libraries(NRemote.Mac.CodecProbe PRIVATE "-framework Foundation"
  "-framework VideoToolbox" "-framework CoreMedia" "-framework CoreVideo")
set_target_properties(NRemote.Mac.CodecProbe PROPERTIES RUNTIME_OUTPUT_DIRECTORY "${CMAKE_SOURCE_DIR}/artifacts/tests")


add_executable(NRemote.Mac.FullscreenProbe EXCLUDE_FROM_ALL
  ../../tests/NRemote.Media.Tests/MacInputProbeWindow.mm)
target_compile_features(NRemote.Mac.FullscreenProbe PRIVATE cxx_std_20)
target_compile_options(NRemote.Mac.FullscreenProbe PRIVATE -fobjc-arc)
target_compile_definitions(NRemote.Mac.FullscreenProbe PRIVATE NR_FULLSCREEN_PROBE)
target_link_libraries(NRemote.Mac.FullscreenProbe PRIVATE NRemote.Mac.Platform
  "-framework AppKit" "-framework ApplicationServices" "-framework ScreenCaptureKit"
  "-framework QuartzCore" "-framework Metal")
set_target_properties(NRemote.Mac.FullscreenProbe PROPERTIES
  RUNTIME_OUTPUT_DIRECTORY "${CMAKE_SOURCE_DIR}/artifacts/tests")
