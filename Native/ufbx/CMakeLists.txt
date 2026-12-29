# ufbx as a shared library. The header has no export macro, so every function is exported; ufbx_shared.c exports the constants.
add_library(ufbx SHARED ufbx_shared.c)
target_include_directories(ufbx PRIVATE "${WEFT_THIRDPARTY}/ufbx")
set_target_properties(ufbx PROPERTIES C_VISIBILITY_PRESET default WINDOWS_EXPORT_ALL_SYMBOLS ON)
if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
  target_link_libraries(ufbx PRIVATE m)
  target_link_options(ufbx PRIVATE -Wl,--no-undefined)
endif()
weft_library(ufbx)
