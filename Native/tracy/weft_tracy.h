/*
 * Our C API over the Tracy profiler's client (ThirdParty/tracy): CPU zones, frame marks, plots, messages, thread names, and GPU zones of a context the engine feeds itself.
 *
 * It is a build mode, not a feature toggle. The library is built with profiling ON (TRACY_ENABLE, and TRACY_ON_DEMAND: nothing is collected or sent until a viewer connects)
 * unless CMake is given -DWEFT_TRACY=OFF, which builds every function as a no-op and makes tr_enabled() return 0. A shipped game carries neither (the exporter leaves the library out),
 * and the engine treats a missing library as "off".
 *
 * Names: Tracy keeps the pointers it is given until it has sent them, so a name is registered once (tr_site, tr_name: the text is copied and lives for the process) and the handle is used
 * afterwards. Functions that take a text and a size copy it. Every function is safe to call from any thread, none throws, and every function is a no-op while no viewer is connected.
 */
#ifndef WEFT_TRACY_H
#define WEFT_TRACY_H

#include <stdint.h>

#ifndef WEFT_TRACY_API
#if defined(_WIN32)
#define WEFT_TRACY_API __declspec(dllexport)
#else
#define WEFT_TRACY_API __attribute__((visibility("default")))
#endif
#endif

#ifdef __cplusplus
extern "C" {
#endif

/** A zone that has begun: pass it to tr_zone_end. The fields are Tracy's; all zero (active 0) when nothing was recorded. */
typedef struct TrZone
{
    uint32_t id;
    int32_t active;
    uint64_t connection;
} TrZone;

/** 1 when the library was built with profiling, 0 when every function is a no-op. */
WEFT_TRACY_API int32_t tr_enabled(void);

/** 1 while a viewer is connected (what Tracy records, and what the zone functions check first). */
WEFT_TRACY_API int32_t tr_connected(void);

/** The version of the Tracy client as major * 10000 + minor * 100 + patch (the viewer has to be the same major and minor). */
WEFT_TRACY_API int32_t tr_client_version(void);

/**
 * Registers a place a zone is made at: the zone's `name` (a text, `nameLength` bytes), the source `file`, `line` and `function` (zero-terminated). The texts are copied. Returns a handle
 * for tr_zone_begin that stays valid for the process (the same handle can be used by any thread any number of times), or 0 when profiling is off.
 */
WEFT_TRACY_API uint64_t tr_site(const char* name, uint32_t nameLength, const char* file, uint32_t line, const char* function, uint32_t color);

/** Registers a name (for a plot or a named frame): the text is copied; returns a handle for tr_plot and tr_frame_mark_named, valid for the process, or 0 when profiling is off. */
WEFT_TRACY_API uint64_t tr_name(const char* name, uint32_t nameLength);

/** Begins a zone at a site of tr_site. */
WEFT_TRACY_API TrZone tr_zone_begin(uint64_t site);

/** Ends a zone, on the thread that began it. */
WEFT_TRACY_API void tr_zone_end(TrZone zone);

/** Adds a text to a zone (what it processed: a file name, a count). The text is copied. */
WEFT_TRACY_API void tr_zone_text(TrZone zone, const char* text, uint32_t length);

/** Adds a number to a zone. */
WEFT_TRACY_API void tr_zone_value(TrZone zone, uint64_t value);

/** The end of a frame (the main frame set). */
WEFT_TRACY_API void tr_frame_mark(void);

/** The end of a frame of the set `name` (a handle of tr_name). */
WEFT_TRACY_API void tr_frame_mark_named(uint64_t name);

/** Plots a value over time on the plot `name` (a handle of tr_name). */
WEFT_TRACY_API void tr_plot(uint64_t name, double value);

/** How a plot is drawn: `format` 0 number, 1 memory, 2 percentage; `step` 1 for steps instead of lines; `fill` 1 to fill the area under the line; `color` 0xRRGGBB, 0 for the default. */
WEFT_TRACY_API void tr_plot_config(uint64_t name, int32_t format, int32_t step, int32_t fill, uint32_t color);

/** A text on the timeline. The text is copied. */
WEFT_TRACY_API void tr_message(const char* text, uint32_t length, uint32_t color);

/** The text of the viewer's "program information" (the game's name, its version, the build). The text is copied. */
WEFT_TRACY_API void tr_app_info(const char* text, uint32_t length);

/** Names the calling thread (in the viewer and for the system). The name is zero-terminated and copied. */
WEFT_TRACY_API void tr_thread_name(const char* name);

/*
 * GPU zones. The engine reads the GPU's timestamps some frames after they were recorded, so a GPU context is fed afterwards, in the order the timestamps were written: a zone is begun at a
 * time and ended at a time, zones nest, and everything is sent from one thread. `period` is nanoseconds a tick; times are in ticks.
 */

/**
 * Opens a GPU context named `name` (zero-terminated) whose clock reads `gpuTime` ticks now, and returns its number (0 to 254), or -1 when none can be made or profiling is off.
 * The context is kept for a viewer that connects later.
 */
WEFT_TRACY_API int32_t tr_gpu_context(int64_t gpuTime, float period, const char* name);

/** Begins a GPU zone of `context` at `site` (a handle of tr_site) at `ticks`. `query` is a number that no other zone event being sent uses. */
WEFT_TRACY_API void tr_gpu_zone_begin(int32_t context, uint64_t site, uint16_t query, int64_t ticks);

/** Ends the innermost GPU zone of `context` that has begun, at `ticks`. `query` is a number that no other zone event being sent uses. */
WEFT_TRACY_API void tr_gpu_zone_end(int32_t context, uint16_t query, int64_t ticks);

#ifdef __cplusplus
}
#endif

#endif
