# The Tracy profiler's client (ThirdParty/tracy: the public/ folder of the release, built from source) behind our small C API (weft_tracy.h), as one shared library.
# A build mode: profiling is ON by default (the library of development builds and the editor); -DWEFT_TRACY=OFF builds the same API with every function a no-op.
# A shipped game does not carry the library at all (the exporter leaves it out), and the engine treats a missing library as "off".
option(WEFT_TRACY "Build the Tracy client into weft_tracy (OFF: every function of it does nothing)" ON)

set(WEFT_TRACY_SOURCES weft_tracy.cpp)
if(WEFT_TRACY)
  list(APPEND WEFT_TRACY_SOURCES "${WEFT_THIRDPARTY}/tracy/TracyClient.cpp")
endif()
add_library(weft_tracy SHARED ${WEFT_TRACY_SOURCES})
target_include_directories(weft_tracy PRIVATE "${WEFT_THIRDPARTY}/tracy" "${CMAKE_CURRENT_LIST_DIR}")
target_compile_definitions(weft_tracy PRIVATE "$<$<NOT:$<CONFIG:Debug>>:NDEBUG>")
if(WIN32)
  target_compile_definitions(weft_tracy PRIVATE "WEFT_TRACY_API=__declspec(dllexport)")
else()
  target_compile_definitions(weft_tracy PRIVATE "WEFT_TRACY_API=__attribute__((visibility(\"default\")))")
endif()
if(WEFT_TRACY)
  target_compile_definitions(weft_tracy PRIVATE
    TRACY_ENABLE            # the client
    TRACY_MANUAL_LIFETIME   # the library starts Tracy itself, on a thread of its own, after it has loaded (it calibrates its timer for 200 ms)
    TRACY_DELAYED_INIT
    TRACY_ON_DEMAND         # nothing is collected until a viewer connects: an idle program pays a check per call
    TRACY_ONLY_LOCALHOST    # the viewer has to run on this machine (a program that listens on the network is not what a dev build should be)
    TRACY_TIMER_FALLBACK    # a CPU without an invariant TSC (a virtual machine, the macOS x64 CI runner) gets a slower clock instead of Tracy aborting the program; the others still read the TSC
    TRACY_NO_CALLSTACK      # no call stacks and no sampling: the zones are the data (managed frames could not be named by the client anyway)
    TRACY_NO_SAMPLING
    TRACY_NO_CODE_TRANSFER
    TRACY_NO_FRAME_IMAGE    # no screen captures
    TRACY_NO_VSYNC_CAPTURE)
  # Tracy sets up its own threads (the listener and the sender) and reads the system's clocks and sockets.
  if(WIN32)
    target_link_libraries(weft_tracy PRIVATE ws2_32 dbghelp advapi32 user32)
  else()
    target_compile_options(weft_tracy PRIVATE -pthread)
    target_link_options(weft_tracy PRIVATE -pthread)
    if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
      target_link_libraries(weft_tracy PRIVATE dl)
    endif()
  endif()
endif()
if(MSVC)
  target_compile_options(weft_tracy PRIVATE /Zc:__cplusplus)
endif()
if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
  target_link_options(weft_tracy PRIVATE -Wl,--no-undefined)
endif()
weft_library(weft_tracy)
