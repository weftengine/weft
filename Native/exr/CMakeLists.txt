# OpenEXR's C core (ThirdParty/openexr) behind our small C API (weft_exr.h), as one shared library, `exr`. The content library reads OpenEXR environment maps with it.
# Vendored: OpenEXRCore with the libdeflate and OpenJPH of that release, and the four headers of Imath it includes (ThirdParty/imath). Zstandard is our own `zstd` library. Not vendored: the C++ library.
set(EXR "${WEFT_THIRDPARTY}/openexr")
set(IMATH "${WEFT_THIRDPARTY}/imath")
set(EXR_GEN "${CMAKE_CURRENT_BINARY_DIR}/gen")

# What upstream's build writes into its configuration headers, for the versions above.
set(OPENEXR_VERSION_MAJOR 3)
set(OPENEXR_VERSION_MINOR 5)
set(OPENEXR_VERSION_PATCH 5)
set(OPENEXR_VERSION 3.5.5)
set(OPENEXR_IMF_NAMESPACE Imf)
set(OPENEXR_INTERNAL_IMF_NAMESPACE Imf_3_5)
set(OPENEXR_NAMESPACE_CUSTOM 0)
set(OPENEXR_ENABLE_API_VISIBILITY ON)
set(OPENEXR_CORE_FUNCTIONS_EMBEDDED ON) # the library's own API is not exported: only ex_* is
set(OPENEXR_USE_INTERNAL_DEFLATE 1)
set(OPENEXR_USE_INTERNAL_ZSTD 0)
set(IMATH_NAMESPACE Imath)
set(IMATH_INTERNAL_NAMESPACE Imath_3_2)
set(IMATH_NAMESPACE_CUSTOM 0)
set(IMATH_USE_NOEXCEPT 1)
set(Imath_VERSION_MAJOR 3)
set(Imath_VERSION_MINOR 2)
set(Imath_VERSION_PATCH 3)
configure_file("${EXR}/cmake/OpenEXRConfig.h.in" "${EXR_GEN}/OpenEXRConfig.h")
configure_file("${EXR}/cmake/OpenEXRConfigInternal.h.in" "${EXR_GEN}/OpenEXRConfigInternal.h")
configure_file("${EXR}/cmake/IlmThreadConfig.h.in" "${EXR_GEN}/IlmThreadConfig.h")
configure_file("${IMATH}/config/ImathConfig.h.in" "${EXR_GEN}/Imath/ImathConfig.h")
foreach(header half.h ImathExport.h ImathNamespace.h ImathPlatform.h)
  configure_file("${IMATH}/src/Imath/${header}" "${EXR_GEN}/Imath/${header}" COPYONLY)
endforeach()

# compression.c includes libdeflate's sources itself. OpenJPH's code for single instruction sets needs compiler flags of its own for each file: it is left out, and OJPH_DISABLE_SIMD keeps it from being asked for.
file(GLOB EXR_CORE "${EXR}/src/lib/OpenEXRCore/*.c" "${EXR}/src/lib/OpenEXRCore/*.cpp")
file(GLOB_RECURSE OPENJPH "${EXR}/external/OpenJPH/src/core/*.cpp" "${EXR}/external/OpenJPH/src/core/*.c")
list(FILTER OPENJPH EXCLUDE REGEX "_(sse|sse2|ssse3|avx|avx2|avx512|vsx|wasm)\\.cpp$")

add_library(exr SHARED weft_exr.c weft_exr_quiet.cpp ${EXR_CORE} ${OPENJPH})
target_include_directories(exr PRIVATE "${CMAKE_CURRENT_LIST_DIR}" "${EXR_GEN}" "${EXR_GEN}/Imath" "${EXR}/src/lib/OpenEXRCore" "${EXR}/external/deflate" "${EXR}/external/OpenJPH/src/core"
  "${EXR}/external/OpenJPH/src/core/openjph")
# NDEBUG in every build: OpenJPH asserts on some damaged blocks, and a file must not be able to stop the program.
target_compile_definitions(exr PRIVATE OJPH_DISABLE_SIMD NDEBUG)
if(WIN32)
  target_compile_definitions(exr PRIVATE "WEFT_EXR_API=__declspec(dllexport)" _CRT_SECURE_NO_WARNINGS)
else()
  target_compile_definitions(exr PRIVATE "WEFT_EXR_API=__attribute__((visibility(\"default\")))")
endif()
# zstd has to sit next to this library at run time: ThirdParty/NativeLibraries.props copies both into every output folder, and the rpath is relative to this library.
target_link_libraries(exr PRIVATE zstd)
if(NOT WIN32)
  set_target_properties(exr PROPERTIES BUILD_WITH_INSTALL_RPATH ON INSTALL_RPATH "$<IF:$<BOOL:${APPLE}>,@loader_path,$ORIGIN>")
endif()
if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
  target_link_libraries(exr PRIVATE m)
  target_link_options(exr PRIVATE -Wl,--no-undefined)
endif()
weft_library(exr)
