# Official source releases are fetched by build.ps1; keep third-party sources outside src.
set(NR_DEPS "${CMAKE_SOURCE_DIR}/artifacts/dependencies")
foreach(dep mbedtls libdatachannel opus)
  if(NOT EXISTS "${NR_DEPS}/${dep}/CMakeLists.txt")
    message(FATAL_ERROR "Missing ${dep}; run the platform dependency preparation script.")
  endif()
endforeach()

set(BUILD_SHARED_LIBS OFF CACHE BOOL "" FORCE)
set(ENABLE_PROGRAMS OFF CACHE BOOL "" FORCE)
set(ENABLE_TESTING OFF CACHE BOOL "" FORCE)
set(MBEDTLS_FATAL_WARNINGS OFF CACHE BOOL "" FORCE)
set(DISABLE_PACKAGE_CONFIG_AND_INSTALL OFF CACHE BOOL "" FORCE)
set(USE_STATIC_MBEDTLS_LIBRARY ON CACHE BOOL "" FORCE)
set(USE_SHARED_MBEDTLS_LIBRARY OFF CACHE BOOL "" FORCE)
set(MBEDTLS_USER_CONFIG_FILE "${CMAKE_CURRENT_LIST_DIR}/mbedtls-user-config.h" CACHE FILEPATH "" FORCE)
add_subdirectory("${NR_DEPS}/mbedtls" "${CMAKE_BINARY_DIR}/deps/mbedtls" EXCLUDE_FROM_ALL)
# libdatachannel and libSRTP use different FindMbedTLS modules. Redirect to the
# same in-tree targets instead of discovering unrelated system crypto libraries.
add_library(MbedTLS::MbedTLS ALIAS mbedtls)
file(WRITE "${CMAKE_FIND_PACKAGE_REDIRECTS_DIR}/mbedtls-config.cmake"
  "set(MbedTLS_FOUND TRUE)\nset(MBEDTLS_FOUND TRUE)\nset(MbedTLS_VERSION 3.6.8)\nset(MBEDTLS_INCLUDE_DIRS \"${NR_DEPS}/mbedtls/include\")\nset(MBEDTLS_LIBRARIES mbedtls mbedx509 mbedcrypto)\n")

set(BUILD_SHARED_LIBS ON CACHE BOOL "" FORCE)
set(BUILD_SHARED_DEPS_LIBS OFF CACHE BOOL "" FORCE)
set(USE_MBEDTLS ON CACHE BOOL "" FORCE)
set(USE_GNUTLS OFF CACHE BOOL "" FORCE)
set(USE_NICE OFF CACHE BOOL "" FORCE)
set(PREFER_SYSTEM_LIB OFF CACHE BOOL "" FORCE)
set(ENABLE_MBEDTLS ON CACHE BOOL "" FORCE)
set(ENABLE_OPENSSL OFF CACHE BOOL "" FORCE)
set(ENABLE_NSS OFF CACHE BOOL "" FORCE)
set(ENABLE_WARNINGS_AS_ERRORS OFF CACHE BOOL "" FORCE)
set(LIBSRTP_TEST_APPS OFF CACHE BOOL "" FORCE)
set(NO_WEBSOCKET ON CACHE BOOL "" FORCE)
set(NO_MEDIA OFF CACHE BOOL "" FORCE)
set(NO_EXAMPLES ON CACHE BOOL "" FORCE)
set(NO_TESTS ON CACHE BOOL "" FORCE)
add_subdirectory("${NR_DEPS}/libdatachannel" "${CMAKE_BINARY_DIR}/deps/libdatachannel" EXCLUDE_FROM_ALL)
set_target_properties(datachannel PROPERTIES
  RUNTIME_OUTPUT_DIRECTORY "${CMAKE_SOURCE_DIR}/artifacts/native/$<CONFIG>"
  LIBRARY_OUTPUT_DIRECTORY "${CMAKE_SOURCE_DIR}/artifacts/native/$<CONFIG>")

# Opus is private to the media engine; statically link the pinned source.
set(BUILD_SHARED_LIBS OFF CACHE BOOL "" FORCE)
set(OPUS_BUILD_SHARED_LIBRARY OFF CACHE BOOL "" FORCE)
set(OPUS_BUILD_TESTING OFF CACHE BOOL "" FORCE)
set(OPUS_BUILD_PROGRAMS OFF CACHE BOOL "" FORCE)
set(OPUS_INSTALL_PKG_CONFIG_MODULE OFF CACHE BOOL "" FORCE)
set(OPUS_INSTALL_CMAKE_CONFIG_MODULE OFF CACHE BOOL "" FORCE)
add_subdirectory("${NR_DEPS}/opus" "${CMAKE_BINARY_DIR}/deps/opus" EXCLUDE_FROM_ALL)
set_target_properties(opus PROPERTIES POSITION_INDEPENDENT_CODE ON)
