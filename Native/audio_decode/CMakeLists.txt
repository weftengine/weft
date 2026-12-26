# The audio decoders (dr_wav, dr_flac, dr_mp3 and stb_vorbis, all public domain or MIT-0/MIT) behind our small C API (weft_audio.h), as one shared library.
# They decode from memory only: the files come through the engine's file system.

# stb_vorbis trusts the sizes a file claims, and sound files come from mods: it is compiled from a copy with our checks (patches/).
set(VORBIS_DIR "${CMAKE_CURRENT_BINARY_DIR}/stb")
weft_patched_sources("${WEFT_THIRDPARTY}/stb" "${CMAKE_CURRENT_LIST_DIR}/patches" "${VORBIS_DIR}" stb_vorbis.c)

add_library(audio_decode SHARED weft_audio.c)
target_include_directories(audio_decode PRIVATE "${WEFT_THIRDPARTY}/dr_libs" "${VORBIS_DIR}")
set_target_properties(audio_decode PROPERTIES C_VISIBILITY_PRESET hidden)
if(NOT WIN32)
  target_link_libraries(audio_decode PRIVATE m)
endif()
if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
  target_link_options(audio_decode PRIVATE -Wl,--no-undefined)
endif()
weft_library(audio_decode)
