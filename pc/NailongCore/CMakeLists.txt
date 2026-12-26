cmake_minimum_required(VERSION 3.20)
project(NailongCore LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_MSVC_RUNTIME_LIBRARY "MultiThreaded$<$<CONFIG:Debug>:Debug>")

set(NV_CODEC_HEADERS_DIR "${CMAKE_SOURCE_DIR}/../../.toolchain/nv-codec-headers" CACHE PATH "Path to nvEncodeAPI.h directory")

add_library(NailongCore SHARED
    src/dxgi_capture.cpp
    src/color_converter.cpp
    src/nvenc_encoder.cpp
    src/mft_encoder.cpp
    src/static_crisp_encoder.cpp
    src/pipeline.cpp
)

target_include_directories(NailongCore
    PUBLIC ${CMAKE_CURRENT_SOURCE_DIR}/include
    PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/src ${NV_CODEC_HEADERS_DIR}
)

target_compile_definitions(NailongCore PRIVATE
    NAILONG_CORE_EXPORTS
    UNICODE
    _UNICODE
    NOMINMAX
    WIN32_LEAN_AND_MEAN
)

target_compile_options(NailongCore PRIVATE
    /W4 /permissive- /utf-8 /EHsc /O2
)

target_link_libraries(NailongCore PRIVATE
    d3d11
    dxgi
    windowscodecs
    mfplat
    mfuuid
    mf
    ole32
    winmm
    gdi32
    user32
)

add_executable(core_smoke_test
    tests/core_smoke_test.cpp
)
target_include_directories(core_smoke_test PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/include)
target_compile_definitions(core_smoke_test PRIVATE UNICODE _UNICODE NOMINMAX WIN32_LEAN_AND_MEAN)
target_compile_options(core_smoke_test PRIVATE /W4 /utf-8 /EHsc /O2)
target_link_libraries(core_smoke_test PRIVATE NailongCore)

add_executable(nvenc_selftest
    tests/nvenc_selftest.cpp
    src/color_converter.cpp
    src/nvenc_encoder.cpp
    src/static_crisp_encoder.cpp
)
target_include_directories(nvenc_selftest PRIVATE ${CMAKE_CURRENT_SOURCE_DIR}/src ${NV_CODEC_HEADERS_DIR})
target_compile_definitions(nvenc_selftest PRIVATE UNICODE _UNICODE NOMINMAX WIN32_LEAN_AND_MEAN)
target_compile_options(nvenc_selftest PRIVATE /W4 /permissive- /utf-8 /EHsc /O2)
target_link_libraries(nvenc_selftest PRIVATE d3d11 dxgi windowscodecs ole32 gdi32 user32)
