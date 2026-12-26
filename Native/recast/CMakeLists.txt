# Recast Navigation (Recast, Detour, DetourCrowd, DetourTileCache from ThirdParty/recastnavigation) behind our C API (weft_recast.h), as one shared library, `recast`.
# Games ship it: it bakes navigation meshes and answers path queries and crowds. The vendored sources are compiled as they are, but for two (below).
# Strict floating point, as Jolt's and V-HACD's builds have it: the same input bakes the same bytes on every compiler and OS (no fused multiply-add, no fast math).
set(WEFT_RECAST_DIR "${WEFT_THIRDPARTY}/recastnavigation")
file(GLOB WEFT_RECAST_SOURCES CONFIGURE_DEPENDS
  "${WEFT_RECAST_DIR}/Recast/Source/*.cpp"
  "${WEFT_RECAST_DIR}/Detour/Source/*.cpp"
  "${WEFT_RECAST_DIR}/DetourCrowd/Source/*.cpp"
  "${WEFT_RECAST_DIR}/DetourTileCache/Source/*.cpp")
# Two files are compiled from copies with our changes (patches/).
set(WEFT_RECAST_PATCHED DetourTileCache/Source/DetourTileCacheBuilder.cpp Detour/Source/DetourNavMeshQuery.cpp)
weft_patched_sources("${WEFT_RECAST_DIR}" "${CMAKE_CURRENT_LIST_DIR}/patches" "${CMAKE_CURRENT_BINARY_DIR}/patched" ${WEFT_RECAST_PATCHED})
foreach(source IN LISTS WEFT_RECAST_PATCHED)
  list(REMOVE_ITEM WEFT_RECAST_SOURCES "${WEFT_RECAST_DIR}/${source}")
  list(APPEND WEFT_RECAST_SOURCES "${CMAKE_CURRENT_BINARY_DIR}/patched/${source}")
endforeach()

add_library(recast SHARED weft_recast.cpp ${WEFT_RECAST_SOURCES})
target_include_directories(recast PRIVATE
  "${CMAKE_CURRENT_LIST_DIR}"
  "${WEFT_RECAST_DIR}/Recast/Include"
  "${WEFT_RECAST_DIR}/Detour/Include"
  "${WEFT_RECAST_DIR}/DetourCrowd/Include"
  "${WEFT_RECAST_DIR}/DetourTileCache/Include")
target_compile_definitions(recast PRIVATE "$<$<NOT:$<CONFIG:Debug>>:NDEBUG>")
if(WIN32)
  target_compile_definitions(recast PRIVATE "WEFT_RECAST_API=__declspec(dllexport)" _CRT_SECURE_NO_WARNINGS)
else()
  target_compile_definitions(recast PRIVATE "WEFT_RECAST_API=__attribute__((visibility(\"default\")))")
endif()
if(MSVC)
  target_compile_options(recast PRIVATE /Zc:__cplusplus /fp:precise)
else()
  target_compile_options(recast PRIVATE -ffp-contract=off)
  if(CMAKE_CXX_COMPILER_ID MATCHES "Clang")
    target_compile_options(recast PRIVATE -ffp-model=precise)
  endif()
endif()
if(CMAKE_SYSTEM_PROCESSOR MATCHES "x86_64|AMD64" AND NOT MSVC)
  target_compile_options(recast PRIVATE -mfpmath=sse)
endif()
if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
  target_link_options(recast PRIVATE -Wl,--no-undefined)
endif()
weft_library(recast)
