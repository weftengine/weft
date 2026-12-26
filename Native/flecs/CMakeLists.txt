# Flecs, from the amalgamated distribution in ThirdParty/flecs, against a copy of its header with patches/ applied.
set(FLECS_PATCHED "${CMAKE_CURRENT_BINARY_DIR}/patched")
weft_patched_sources("${WEFT_THIRDPARTY}/flecs" "${CMAKE_CURRENT_LIST_DIR}/patches" "${FLECS_PATCHED}" include/flecs.h)

add_library(flecs SHARED "${WEFT_THIRDPARTY}/flecs/source/flecs.c")
target_include_directories(flecs PRIVATE "${FLECS_PATCHED}/include")
# FLECS_NDEBUG in every configuration: debug builds of Flecs have other struct layouts (ecs_ref_t, ecs_map_t…), and the
# bindings are generated against this one (Tools/Weft.Build/Bindings/Configs/flecs.json).
target_compile_definitions(flecs PRIVATE flecs_EXPORTS FLECS_NDEBUG)
if(WIN32)
  target_link_libraries(flecs PRIVATE ws2_32 dbghelp)
else()
  target_link_libraries(flecs PRIVATE m pthread)
endif()
weft_library(flecs)
