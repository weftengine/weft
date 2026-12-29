cmake_minimum_required(VERSION 3.20)

# The oldest macOS the libraries run on, the one Docs/getting-started/download.md promises. Without it they need the macOS of the machine that builds them, and so does every game exported for a Mac (its Info.plist says
# the newest version that one of its libraries needs). It has no effect on other systems, and it has to come before project().
set(CMAKE_OSX_DEPLOYMENT_TARGET 15.0 CACHE STRING "The oldest macOS the libraries run on" FORCE)

# The engine's version is not in here: these libraries change with their sources only, so a release that changes none of them does not build them again (the cache of CI: .github/actions/setup).
project(WeftNative LANGUAGES C CXX)
if(APPLE)
  enable_language(OBJC)
endif()

set(CMAKE_C_STANDARD 11)
set(CMAKE_CXX_STANDARD 17)
set(CMAKE_POSITION_INDEPENDENT_CODE ON)
set(CMAKE_C_VISIBILITY_PRESET hidden)
set(CMAKE_CXX_VISIBILITY_PRESET hidden)
set(CMAKE_VISIBILITY_INLINES_HIDDEN ON)
if(NOT CMAKE_BUILD_TYPE)
  set(CMAKE_BUILD_TYPE Release)
endif()

# A Windows has the C runtime (ucrtbase.dll) and not the compiler's (vcruntime140.dll) and C++'s (msvcp140.dll): a player would have to install those, so they are linked in. The C runtime stays the shared one, so that
# memory one library allocates can be freed by another (libktx's files, by BasisEncoder). Tests/Weft.Native.Tests/WindowsLibraryTests.cs checks what the libraries need.
if(MSVC)
  set(CMAKE_MSVC_RUNTIME_LIBRARY MultiThreaded)
  add_link_options(/NODEFAULTLIB:libucrt.lib /DEFAULTLIB:ucrt.lib)
endif()

# Libraries land in Bin/native/<rid>, where the tests and the samples pick them up.
if(CMAKE_SYSTEM_NAME STREQUAL "Windows")
  set(WEFT_OS win)
elseif(CMAKE_SYSTEM_NAME STREQUAL "Darwin")
  set(WEFT_OS osx)
else()
  set(WEFT_OS linux)
endif()
if(CMAKE_SYSTEM_PROCESSOR MATCHES "arm64|aarch64|ARM64")
  set(WEFT_ARCH arm64)
else()
  set(WEFT_ARCH x64)
endif()
set(WEFT_OUT "${CMAKE_CURRENT_LIST_DIR}/../Bin/native/${WEFT_OS}-${WEFT_ARCH}")
set(WEFT_THIRDPARTY "${CMAKE_CURRENT_LIST_DIR}/../ThirdParty")

function(weft_library target)
  set_target_properties(${target} PROPERTIES
    LIBRARY_OUTPUT_DIRECTORY "${WEFT_OUT}"
    RUNTIME_OUTPUT_DIRECTORY "${WEFT_OUT}")
  foreach(config Debug Release RelWithDebInfo MinSizeRel)
    string(TOUPPER ${config} upper)
    set_target_properties(${target} PROPERTIES
      LIBRARY_OUTPUT_DIRECTORY_${upper} "${WEFT_OUT}"
      RUNTIME_OUTPUT_DIRECTORY_${upper} "${WEFT_OUT}")
  endforeach()
endfunction()

# Copies vendored source files into `out` (at the same paths as under `root`) and applies the library's patches to the copies, in the order of their names. ThirdParty/ stays as upstream shipped it.
# A patch that does not apply exactly stops the build: after an update of the library it has to be made again, or removed because upstream has the fix. Native/README.md says how.
function(weft_patched_sources root patches out)
  find_package(Git REQUIRED QUIET)
  file(GLOB patch_files CONFIGURE_DEPENDS "${patches}/*.patch")
  list(SORT patch_files)
  if(NOT patch_files)
    message(FATAL_ERROR "No patches in ${patches}.")
  endif()

  set(work "${out}.work")
  file(REMOVE_RECURSE "${work}")
  foreach(source IN LISTS ARGN)
    file(READ "${root}/${source}" text)
    string(REPLACE "\r\n" "\n" text "${text}")
    file(CONFIGURE OUTPUT "${work}/${source}" CONTENT "@text@" @ONLY NEWLINE_STYLE LF) # not file(WRITE): on Windows it writes CRLF, and no patch applies
  endforeach()

  # Without the ceiling, git finds the engine's repository above the build directory, and skips every file of the patch without an error.
  get_filename_component(ceiling "${work}" DIRECTORY)
  foreach(patch IN LISTS patch_files)
    execute_process(
      COMMAND "${CMAKE_COMMAND}" -E env --unset=GIT_DIR --unset=GIT_WORK_TREE "GIT_CEILING_DIRECTORIES=${ceiling}"
              "${GIT_EXECUTABLE}" -c core.autocrlf=false apply --whitespace=nowarn "${patch}"
      WORKING_DIRECTORY "${work}"
      RESULT_VARIABLE result
      ERROR_VARIABLE error)
    if(NOT result EQUAL 0)
      message(FATAL_ERROR "The patch ${patch} does not apply to ${root}:\n${error}\nIf the library was updated, make the patch again or remove it (Native/README.md).")
    endif()
  endforeach()

  foreach(source IN LISTS ARGN)
    configure_file("${work}/${source}" "${out}/${source}" COPYONLY) # a copy that did not change keeps its time, and is not compiled again
    set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS "${root}/${source}")
  endforeach()
  set_property(DIRECTORY APPEND PROPERTY CMAKE_CONFIGURE_DEPENDS ${patch_files})
endfunction()

add_subdirectory(flecs)
add_subdirectory(luau)
add_subdirectory(freetype)
add_subdirectory(imgui)
add_subdirectory(vma)
add_subdirectory(meshoptimizer)
add_subdirectory(cgltf)
add_subdirectory(ufbx)
add_subdirectory(stb)
add_subdirectory(audio_decode)
add_subdirectory(zstd)
add_subdirectory(ktx)
add_subdirectory(exr)
add_subdirectory(slang_c)
add_subdirectory(jolt)
add_subdirectory(vhacd)
add_subdirectory(recast)
add_subdirectory(tracy)
add_subdirectory(rmlui)
add_subdirectory(net)
if(APPLE)
  add_subdirectory(metal_c)
endif()
