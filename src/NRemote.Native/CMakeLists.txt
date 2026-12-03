add_library(NRemote.Native SHARED
  Engine/DisplayCatalog.cpp
  Engine/DisplayConfiguration.cpp
  Capture/DesktopCapture.cpp
  Capture/CursorlessCapture.cpp
  Capture/DesktopVideoSource.cpp
  Codec/CodecProbe.cpp
  Codec/VideoEncoder.cpp
  Codec/ColourConverter.cpp
  Codec/VideoDecoder.cpp
  Codec/D3D11HevcDecoder.cpp
  Codec/VideoCapabilities.cpp
  Codec/VideoCodecProbe.cpp
  ../NRemote.Media/Transport/RtcPeer.cpp
  ../NRemote.Media/Audio/AudioStream.cpp
  Audio/WasapiAudio.cpp
  Transport/MediaSession.cpp
  Transport/RtcProbe.cpp
  Renderer/SwapChainOutput.cpp
  Input/InputLease.cpp
)
target_compile_features(NRemote.Native PRIVATE cxx_std_20)
target_compile_definitions(NRemote.Native PRIVATE UNICODE _UNICODE NOMINMAX WIN32_LEAN_AND_MEAN NR_EXPORTS)
target_include_directories(NRemote.Native PUBLIC "${CMAKE_CURRENT_SOURCE_DIR}/Interop")
set(NR_FFMPEG "${CMAKE_SOURCE_DIR}/artifacts/ffmpeg")
if(NOT EXISTS "${NR_FFMPEG}/bin/avcodec.lib" OR NOT EXISTS "${NR_FFMPEG}/bin/avcodec-62.dll")
  message(FATAL_ERROR "Missing pinned FFmpeg; run scripts/prepare-windows-media.ps1")
endif()
target_include_directories(NRemote.Native SYSTEM PRIVATE "${NR_FFMPEG}/include")
target_link_libraries(NRemote.Native PRIVATE "${NR_FFMPEG}/bin/avcodec.lib" "${NR_FFMPEG}/bin/avutil.lib" dxguid)
add_custom_command(TARGET NRemote.Native POST_BUILD
  COMMAND ${CMAKE_COMMAND} -E copy_if_different "${NR_FFMPEG}/bin/avcodec-62.dll" "${NR_FFMPEG}/bin/avutil-60.dll" $<TARGET_FILE_DIR:NRemote.Native>)
target_link_libraries(NRemote.Native PRIVATE d3d11 d3dcompiler dxgi shcore user32 gdi32 windowsapp ole32 mf mfplat mfuuid cfgmgr32 datachannel opus mmdevapi uuid)
if(MSVC)
  target_compile_options(NRemote.Native PRIVATE /W4 /permissive- /utf-8 /EHsc)
endif()
set_target_properties(NRemote.Native PROPERTIES
  RUNTIME_OUTPUT_DIRECTORY "${CMAKE_SOURCE_DIR}/artifacts/native/$<CONFIG>"
  LIBRARY_OUTPUT_DIRECTORY "${CMAKE_SOURCE_DIR}/artifacts/native/$<CONFIG>"
  ARCHIVE_OUTPUT_DIRECTORY "${CMAKE_BINARY_DIR}/lib/$<CONFIG>"
)
