# TinyEXR's reader (ThirdParty/tinyexr) behind our small C API (weft_exr.h), as one shared library, `exr`. The content library reads OpenEXR environment maps with it.
# Not vendored: the writer's API, HTJ2K (EXR_NO_JPH), GPU decoding, and Zstandard (EXR_NO_ZSTD): TinyEXR's has another number and another layout than that of OpenEXR 3.5, so it reads no file of another program.
set(TINYEXR "${WEFT_THIRDPARTY}/tinyexr")
file(GLOB TINYEXR_FILES RELATIVE "${TINYEXR}" CONFIGURE_DEPENDS "${TINYEXR}/src/*.c" "${TINYEXR}/src/*.h")
# All of them are copied, not only those that a patch changes: a source finds the headers next to itself first.
weft_patched_sources("${TINYEXR}" "${CMAKE_CURRENT_LIST_DIR}/patches" "${CMAKE_CURRENT_BINARY_DIR}/patched" ${TINYEXR_FILES})
set(TINYEXR_SOURCES ${TINYEXR_FILES})
list(FILTER TINYEXR_SOURCES INCLUDE REGEX "\\.c$")
list(TRANSFORM TINYEXR_SOURCES PREPEND "${CMAKE_CURRENT_BINARY_DIR}/patched/")

add_library(exr SHARED weft_exr.c ${TINYEXR_SOURCES})
target_include_directories(exr PRIVATE "${CMAKE_CURRENT_LIST_DIR}" "${TINYEXR}/include" "${CMAKE_CURRENT_BINARY_DIR}/patched/src" "${TINYEXR}/deps/math")
target_compile_definitions(exr PRIVATE EXR_NO_JPH=1 EXR_NO_ZSTD=1 "$<$<NOT:$<CONFIG:Debug>>:NDEBUG>")
if(WIN32)
  target_compile_definitions(exr PRIVATE "WEFT_EXR_API=__declspec(dllexport)" _CRT_SECURE_NO_WARNINGS)
else()
  target_compile_definitions(exr PRIVATE "WEFT_EXR_API=__attribute__((visibility(\"default\")))")
endif()
if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
  target_link_libraries(exr PRIVATE m)
  target_link_options(exr PRIVATE -Wl,--no-undefined)
endif()
weft_library(exr)
