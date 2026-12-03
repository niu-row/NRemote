add_library(NRemote.Mac.Platform SHARED
  Platform/Platform.mm
  Platform/DisplayModeLease.mm
  Input/InputLease.mm
  UI/App.mm)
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
