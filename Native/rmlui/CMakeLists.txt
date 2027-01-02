# RmlUi (ThirdParty/rmlui: the core, the FreeType font engine and the debugger) with our C API over it, as one shared library, `rmlui`. RmlUi is built as a static library would be
# (RMLUI_STATIC_LIB: its own API is not exported) and the symbols are hidden, so what the library exports is weft_rmlui.h and nothing else. The glyphs come from our freetype.
# The whole tree is copied for the patches (patches/): its files include each other by their place in it.
set(RMLUI_UPSTREAM "${WEFT_THIRDPARTY}/rmlui")
set(RMLUI_PATTERNS)
foreach(folder Include Source)
  foreach(kind h hpp inl cpp)
    list(APPEND RMLUI_PATTERNS "${RMLUI_UPSTREAM}/${folder}/*.${kind}")
  endforeach()
endforeach()
file(GLOB_RECURSE RMLUI_FILES RELATIVE "${RMLUI_UPSTREAM}" CONFIGURE_DEPENDS ${RMLUI_PATTERNS})
set(RMLUI "${CMAKE_CURRENT_BINARY_DIR}/patched")
weft_patched_sources("${RMLUI_UPSTREAM}" "${CMAKE_CURRENT_SOURCE_DIR}/patches" "${RMLUI}" ${RMLUI_FILES})
file(GLOB RMLUI_SOURCES CONFIGURE_DEPENDS
  "${RMLUI}/Source/Core/*.cpp" "${RMLUI}/Source/Core/Elements/*.cpp" "${RMLUI}/Source/Core/FontEngineDefault/*.cpp" "${RMLUI}/Source/Core/Layout/*.cpp"
  "${RMLUI}/Source/Debugger/*.cpp")
# lexbor reads HTML pages (weft_html.cpp): its core, DOM and HTML parser, and nothing of CSS or encodings.
set(LEXBOR "${WEFT_THIRDPARTY}/lexbor/source")
if(WIN32)
  set(LEXBOR_PORT windows_nt)
else()
  set(LEXBOR_PORT posix)
endif()
file(GLOB_RECURSE LEXBOR_SOURCES CONFIGURE_DEPENDS "${LEXBOR}/lexbor/core/*.c" "${LEXBOR}/lexbor/dom/*.c" "${LEXBOR}/lexbor/html/*.c" "${LEXBOR}/lexbor/ns/*.c" "${LEXBOR}/lexbor/tag/*.c"
  "${LEXBOR}/lexbor/ports/${LEXBOR_PORT}/*.c")
# QuickJS-NG runs the JavaScript of pages (weft_js.cpp): the language alone, without its library of files and processes. Patched for the limits of pages of mods (quickjs-patches/).
set(QUICKJS "${CMAKE_CURRENT_BINARY_DIR}/quickjs")
weft_patched_sources("${WEFT_THIRDPARTY}/quickjs" "${CMAKE_CURRENT_SOURCE_DIR}/quickjs-patches" "${QUICKJS}" quickjs-amalgam.c quickjs.h)
add_library(rmlui SHARED ${RMLUI_SOURCES} ${LEXBOR_SOURCES} "${QUICKJS}/quickjs-amalgam.c" weft_html.cpp weft_js.cpp weft_js_runtime.cpp weft_js_tree.cpp weft_js_elements.cpp weft_js_style.cpp weft_js_events.cpp weft_js_document.cpp weft_js_synthetic.cpp weft_rmlui.cpp weft_rmlui_host.cpp weft_rmlui_dom.cpp)
if(UNIX)
  target_link_libraries(rmlui PRIVATE m ${CMAKE_DL_LIBS})
endif()
# Not Source/Core: it has a Memory.h, which is the <memory.h> of lexbor where file names ignore case (Windows, macOS).
target_include_directories(rmlui PRIVATE "${LEXBOR}" "${QUICKJS}" "${RMLUI}/Include" "${RMLUI}/Source" "${CMAKE_CURRENT_SOURCE_DIR}")
target_compile_definitions(rmlui PRIVATE RMLUI_STATIC_LIB RMLUI_FONT_ENGINE_FREETYPE LEXBOR_STATIC "RMLUI_VERSION=\"6.3\"")
target_link_libraries(rmlui PRIVATE freetype)
# The CSS of pages. It asks an element's style, which is a header of RmlUi's core ("Core/ElementStyle.h").
target_sources(rmlui PRIVATE weft_calc.cpp weft_css.cpp weft_css_lexer.cpp weft_css_color.cpp weft_css_background.cpp weft_css_selector.cpp weft_grid.cpp weft_grid_parse.cpp weft_grid_place.cpp weft_grid_tracks.cpp)
# The API macro of weft_rmlui.h: default visibility on Linux and macOS (everything else is hidden), dllexport on Windows.
if(WIN32)
  target_compile_definitions(rmlui PRIVATE "WEFT_RMLUI_API=__declspec(dllexport)")
else()
  target_compile_definitions(rmlui PRIVATE "WEFT_RMLUI_API=__attribute__((visibility(\"default\")))")
  set_target_properties(rmlui PROPERTIES BUILD_WITH_INSTALL_RPATH ON INSTALL_RPATH "$<IF:$<BOOL:${APPLE}>,@loader_path,$ORIGIN>")
endif()
weft_library(rmlui)
