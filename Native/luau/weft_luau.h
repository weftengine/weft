/* Our layer over Luau's C API, built into the luau library (Native/luau/CMakeLists.txt).
 *
 * Luau is built with LUA_USE_LONGJMP: an error is a longjmp to the nearest protected call. A longjmp must never cross a managed
 * frame, so managed code never calls anything that can raise an error on input a script controls (lua_error, lua_call, the
 * luaL_check* family, calls that run metamethods…): the bindings leave those out (Configs/luau.json). What remains can only raise
 * on a programming error (writing a read-only table, no stack space after lua_checkstack) or when memory runs out, and memory
 * is handled here: only an allocation made by Luau code can be refused; one made by a managed function, or by the host outside a
 * call, never is, and going over the limit raises the error when the managed function returns.
 *
 * Managed functions are not pushed with lua_pushcclosurek; weft_luau_pushfunction wraps them in a C function that counts
 * the managed depth, turns a negative result into lua_error and raises the deferred memory error.
 *
 * One state belongs to one thread at a time. */
#pragma once

#include <stddef.h>
#include <stdint.h>

#include "lua.h"

#ifndef WEFT_LUAU_API
#define WEFT_LUAU_API extern
#endif

#ifdef __cplusplus
extern "C" {
#endif

/* What a protected call or a resume ended with. */
typedef enum weft_luau_result
{
    WEFT_LUAU_OK = 0,
    /* weft_luau_resume: the coroutine yielded. */
    WEFT_LUAU_YIELDED = 1,
    /* A script error; the message (with a traceback, for weft_luau_pcall) is on top of the stack. */
    WEFT_LUAU_RUNTIME_ERROR = 2,
    /* The call outlived its time budget; the message is on top of the stack. */
    WEFT_LUAU_TIMEOUT = 3,
    /* A memory limit was exceeded. */
    WEFT_LUAU_MEMORY_ERROR = 4,
    /* weft_luau_load: the source did not compile; the message is on top of the stack. */
    WEFT_LUAU_COMPILE_ERROR = 5,
} weft_luau_result;

/* A function implemented in managed code: returns the number of results it left on top of the stack, or
 * WEFT_LUAU_RAISE with the error value on top of the stack. Upvalue 1 is ours: the function's own upvalues start at 2
 * (lua_upvalueindex(i + 1) for its i-th). */
typedef int (*weft_luau_function)(lua_State* L);

#define WEFT_LUAU_RAISE (-1)

/* What a managed function returns to yield the thread it runs in, with no results: whatever the next weft_luau_resume passes
 * becomes the results of the call, as for any C function that yields without a continuation. A thread that cannot yield (inside a
 * metamethod, a protected call of the host, a module's top level) gets Luau's own "attempt to yield across metamethod/C-call
 * boundary" error instead. */
#define WEFT_LUAU_YIELD (-2)

/* A new state with the allocator, interrupt and memory accounting installed. memory_limit is a hard limit on the bytes the
 * state may allocate while Luau code runs (0: none). Native code generation is created when the machine supports it. */
WEFT_LUAU_API lua_State* weft_luau_newstate(size_t memory_limit);

/* Closes a state made by weft_luau_newstate. */
WEFT_LUAU_API void weft_luau_close(lua_State* L);

/* Changes the hard limit (0: none). Set it after the libraries are open: an allocation that fails outside a protected call cannot be caught. */
WEFT_LUAU_API void weft_luau_set_memory_limit(lua_State* L, size_t bytes);

/* Bytes allocated by the state. */
WEFT_LUAU_API size_t weft_luau_memory_used(lua_State* L);

/* A soft limit on a memory category (lua_setmemcat), in bytes, 0 for none. Going over it raises a memory error in code of that
 * category at every function call or loop iteration until a collection brings it below the limit or the outermost call returns, so a
 * script cannot get past it with pcall. It can be exceeded by what one operation allocates; the hard limit of weft_luau_newstate cannot. */
WEFT_LUAU_API void weft_luau_set_category_limit(lua_State* L, int category, size_t bytes);

/* The time budget of a protected call or resume that is not given one, in milliseconds (0: none). */
WEFT_LUAU_API void weft_luau_set_time_budget(lua_State* L, int milliseconds);

/* Declares a global whose fields change (a host object): scripts compiled from now on read `name.field` every time. Without it the
 * compiler resolves a chain of globals once, when the function loads, and caches the value. Call it before the scripts that use it are loaded. */
WEFT_LUAU_API void weft_luau_add_mutable_global(lua_State* L, const char* name);

/* Whether native code generation is on for this state. */
WEFT_LUAU_API int weft_luau_native_enabled(lua_State* L);

/* Pushes a function that calls fn, with nup upvalues taken from the top of the stack (see weft_luau_function). */
WEFT_LUAU_API void weft_luau_pushfunction(lua_State* L, weft_luau_function fn, const char* debug_name, int nup);

/* A time budget that is running: the caller gives the memory (it lives as long as the call it is for), and only the library reads or writes it. */
typedef struct weft_luau_budget
{
    struct weft_luau_budget* outer;
    double deadline;
    int milliseconds;
    int expired;
    int shared;
} weft_luau_budget;

/* Starts a time budget (milliseconds, 0 for the default one) that every call made until weft_luau_end_budget shares: what runs a script once per
 * row of a table holds all the rows to one budget. Every begin has its end, in reverse order. */
WEFT_LUAU_API void weft_luau_begin_budget(lua_State* L, weft_luau_budget* budget, int milliseconds);
WEFT_LUAU_API void weft_luau_end_budget(lua_State* L, weft_luau_budget* budget);

/* lua_pcall with a traceback appended to a string error and a time budget (milliseconds, 0 for the default one). A call made inside another
 * has its own budget, but never more than the one around it has left (0: just that), and a call that used up its own leaves the one around it running. Once
 * the time has passed every function call or loop iteration raises until the call returns, so a script cannot get past it with pcall. */
WEFT_LUAU_API weft_luau_result weft_luau_pcall(lua_State* L, int nargs, int nresults, int budget_milliseconds);

/* lua_resume under the same time budget rules. A failure leaves the message on top of the coroutine's stack. */
WEFT_LUAU_API weft_luau_result weft_luau_resume(lua_State* L, lua_State* from, int nargs, int budget_milliseconds);

/* Compiles source and pushes it as a function (WEFT_LUAU_OK), or pushes the compile error. The bytecode never leaves the
 * library. With native code generation on, a chunk that starts with --!native is compiled to machine code. env is the stack index
 * of the function's environment, 0 for the globals. */
WEFT_LUAU_API weft_luau_result weft_luau_load(lua_State* L, const char* chunk_name, const char* source, size_t size, int env);

/* Whose code is whose. The environment of a function says who its code belongs to, whoever calls it and on whatever thread: the owner
 * (a number the host chooses, not 0) is kept in the metatable of the environment, which no script can reach. */

/* Marks the table at index, which must have a metatable, as the environment of an owner's code. */
WEFT_LUAU_API void weft_luau_set_environment_owner(lua_State* L, int index, int owner);

/* The owner of the Luau function at index: 0 for a native function, for another value, and when its environment has no owner. */
WEFT_LUAU_API int weft_luau_function_owner(lua_State* L, int index);

/* The owner of the Luau code that is calling the managed function that runs: the nearest function that is not a native one, so that
 * pcall(fs.write_text, ...) is the caller's. A thread with only native functions (coroutine.wrap(fs.write_text)) has its thread data. */
WEFT_LUAU_API int weft_luau_caller_owner(lua_State* L);

/* Frees memory that luau_compile returned (it comes from this library's C runtime, which is not necessarily the caller's). */
WEFT_LUAU_API void weft_luau_free(void* memory);


/* ---- For the debugger (Weft.Scripting's LuauDebugger) ----------------------------------------------------------------------------- */

/* Called on the VM's thread, at the next safepoint of the Luau code that is running (a call, a return or a loop iteration), after weft_luau_request_pause. */
typedef void (*weft_luau_pause_hook)(lua_State* L);

/* Sets the function weft_luau_request_pause leads to (NULL: none). */
WEFT_LUAU_API void weft_luau_set_pause_hook(lua_State* L, weft_luau_pause_hook hook);

/* Makes the VM call the pause hook at its next safepoint. Safe to call from any thread: this is how another thread reaches the thread the VM runs on. */
WEFT_LUAU_API void weft_luau_request_pause(lua_State* L);

/* Called when a script error that nothing in the script catches is about to leave the outermost call or resume, with the stack of the failing code still in place and the
 * error value on top of it. first_level is the level of the failing code for lua_getinfo, lua_getlocal... (0 for a coroutine whose resume failed, 1 inside the error handler of
 * weft_luau_pcall, where level 0 is the handler). Not called for a time budget or memory error. */
typedef void (*weft_luau_error_hook)(lua_State* L, int first_level);

/* Sets the error hook (NULL: none). */
WEFT_LUAU_API void weft_luau_set_error_hook(lua_State* L, weft_luau_error_hook hook);

/* From now on weft_luau_has_returned says whether the outermost call of the thread that runs now has returned: a step ends when the engine gets the control back, and its next call has a stack
 * that looks the same. */
WEFT_LUAU_API void weft_luau_watch_return(lua_State* L);
WEFT_LUAU_API int weft_luau_has_returned(lua_State* L);

/* The register of the n-th active local of a function on the stack (as lua_getlocal counts them), or -1. Of several locals of one name the one in the highest register is the one the code sees:
 * lua_getlocal gives them in the order their scopes end. */
WEFT_LUAU_API int weft_luau_local_register(lua_State* L, int level, int n);

/* What weft_luau_suspend takes away, to give it back with weft_luau_restore. */
typedef struct weft_luau_suspension
{
    /* The budget of the call that was running (NULL: none), and when it was stopped. */
    weft_luau_budget* budget;
    double time;
    int running;
} weft_luau_suspension;

/* Stops the clock of the calls that are running while a debugger holds them: their time budgets do not run, and an allocation is the host's (it never fails). What the
 * debugger calls meanwhile (evaluating an expression) has only the budget it is given. */
WEFT_LUAU_API void weft_luau_suspend(lua_State* L, weft_luau_suspension* state);

/* Ends the suspension: the calls have the time they had left. */
WEFT_LUAU_API void weft_luau_restore(lua_State* L, const weft_luau_suspension* state);

#ifdef __cplusplus
}
#endif
