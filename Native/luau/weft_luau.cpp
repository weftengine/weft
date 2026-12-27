// See weft_luau.h for what this layer is for.
#include "weft_luau.h"

#include <atomic>
#include <stdio.h>
#include <stdlib.h>
#include <string>
#include <vector>

#include "lualib.h"
#include "luacode.h"
#include "lapi.h"
#include "ldebug.h"
#include "ldo.h"
#include "lfunc.h"
#include "lstate.h"
#include "ltable.h"
#include "Luau/CodeGen.h"

namespace
{

struct Vm
{
    size_t memoryLimit = 0;
    size_t memoryUsed = 0;
    // True while Luau code is the topmost thing running (inside a protected call or resume, and not inside a managed function that
    // it called). Only then may an allocation fail: an error raised anywhere else has nothing to catch it, or would unwind managed code.
    bool luauRunning = false;
    bool managedOverLimit = false;

    size_t categoryLimit[LUA_MEMORY_CATEGORIES] = {};
    int categoryOver = -1;

    int defaultBudget = 0;
    weft_luau_budget* budget = nullptr; // of the innermost call, null when nothing runs
    unsigned ticks = 0;

    bool native = false;
    int tracebackRef = LUA_NOREF; // the error handler of weft_luau_pcall

    // The debugger's: a request from another thread, and what to call for it and for errors nothing catches.
    std::atomic<bool> pauseRequested{false};
    weft_luau_pause_hook pauseHook = nullptr;
    weft_luau_error_hook errorHook = nullptr;

    // A thread whose outermost call the debugger waits for, and whether that has returned.
    lua_State* watched = nullptr;
    bool watchedReturned = false;

    // Globals the host sets to things whose members change (objects): the compiler must not cache `global.field` in the function.
    std::vector<std::string> mutableGlobals;
};

Vm* vmOf(lua_State* L)
{
    return static_cast<Vm*>(lua_callbacks(L)->userdata);
}

void* allocate(void* ud, void* ptr, size_t osize, size_t nsize)
{
    Vm* vm = static_cast<Vm*>(ud);
    if (nsize == 0)
    {
        free(ptr);
        vm->memoryUsed -= osize;
        return nullptr;
    }

    if (nsize > osize && vm->memoryLimit != 0 && vm->memoryUsed + (nsize - osize) > vm->memoryLimit)
    {
        // Luau code is running: the allocation fails and Luau raises the memory error. Managed code and the host must not be unwound,
        // so they get their memory and the error is raised when the managed function returns (trampoline).
        if (vm->luauRunning)
            return nullptr;
        vm->managedOverLimit = true;
    }

    void* block = realloc(ptr, nsize);
    if (!block)
    {
        if (!vm->luauRunning)
        {
            fputs("weft_luau: out of memory while managed code was running\n", stderr);
            abort();
        }
        return nullptr;
    }

    vm->memoryUsed = vm->memoryUsed - osize + nsize;
    return block;
}

void onAllocate(lua_State* L, void*, size_t, size_t, uint8_t memcat, int, int)
{
    Vm* vm = vmOf(L);
    size_t limit = vm->categoryLimit[memcat];
    if (limit != 0 && lua_totalbytes(L, memcat) > limit)
        vm->categoryOver = memcat;
}

void interrupt(lua_State* L, int gc)
{
    if (gc >= 0)
        return;

    Vm* vm = vmOf(L);

    if (vm->pauseRequested.load(std::memory_order_relaxed) && vm->pauseRequested.exchange(false) && vm->pauseHook)
        vm->pauseHook(L);

    if (vm->categoryOver >= 0 && L->activememcat == vm->categoryOver)
    {
        // The flag stays while the category is over its limit, so a script's own pcall cannot swallow the error; a collection that gave the memory back ends it.
        if (lua_totalbytes(L, vm->categoryOver) > vm->categoryLimit[vm->categoryOver])
            luaD_throw(L, LUA_ERRMEM);
        vm->categoryOver = -1;
    }

    weft_luau_budget* budget = vm->budget;
    if (!budget || budget->deadline == 0)
        return;

    // Once the deadline has passed it stays passed until the call it was set for returns, so a script's own pcall cannot swallow it.
    if (!budget->expired)
    {
        if ((++vm->ticks & 127) != 0 || lua_clock() < budget->deadline)
            return;
        budget->expired = 1;
    }

    lua_pushfstring(L, "script exceeded its time budget of %d ms", budget->milliseconds);
    lua_error(L);
}

int trampoline(lua_State* L)
{
    Vm* vm = vmOf(L);
    weft_luau_function fn = reinterpret_cast<weft_luau_function>(lua_tolightuserdata(L, lua_upvalueindex(1)));

    bool wasRunning = vm->luauRunning;
    vm->luauRunning = false;
    int results = fn(L);
    vm->luauRunning = wasRunning;

    if (vm->managedOverLimit)
    {
        vm->managedOverLimit = false;
        if (vm->memoryUsed > vm->memoryLimit)
            luaD_throw(L, LUA_ERRMEM);
    }

    if (results == WEFT_LUAU_YIELD)
        return lua_yield(L, 0);

    if (results < 0)
        lua_error(L);
    return results;
}

bool expired(const Vm* vm)
{
    return vm->budget && vm->budget->expired;
}

int tracebackHandler(lua_State* L)
{
    Vm* vm = vmOf(L);
    if (vm->errorHook && !expired(vm))
        vm->errorHook(L, 1);

    if (const char* message = lua_tolstring(L, 1, nullptr))
    {
        luaL_traceback(L, L, message, 1);
        return 1;
    }

    return 1; // not a string: the error value as it is
}

weft_luau_result classify(Vm* vm, int status)
{
    switch (status)
    {
    case LUA_OK:
        return WEFT_LUAU_OK;
    case LUA_YIELD:
        return WEFT_LUAU_YIELDED;
    case LUA_ERRMEM:
        return WEFT_LUAU_MEMORY_ERROR;
    default:
        return expired(vm) ? WEFT_LUAU_TIMEOUT : WEFT_LUAU_RUNTIME_ERROR;
    }
}

// A call has the time of its own budget, and never more than what the calls around it have left.
void enter(Vm* vm, weft_luau_budget* budget, int milliseconds)
{
    weft_luau_budget* outer = vm->budget;
    if (!outer && milliseconds <= 0)
        milliseconds = vm->defaultBudget;

    double deadline = milliseconds > 0 ? lua_clock() + milliseconds / 1000.0 : 0;
    budget->outer = outer;
    budget->shared = outer && outer->deadline != 0 && (deadline == 0 || outer->deadline <= deadline);
    budget->deadline = budget->shared ? outer->deadline : deadline;
    budget->milliseconds = budget->shared ? outer->milliseconds : milliseconds;
    budget->expired = budget->shared ? outer->expired : 0;
    vm->budget = budget;
}

void leave(Vm* vm, const weft_luau_budget* budget)
{
    vm->budget = budget->outer;
    if (budget->shared && budget->expired)
        budget->outer->expired = 1;
    if (!budget->outer)
        vm->categoryOver = -1;
}

// Where the metatable of an environment keeps the owner.
constexpr int kOwnerSlot = 1;

int ownerOf(const Closure* function)
{
    const LuaTable* metatable = function->isC ? nullptr : function->env->metatable;
    if (!metatable)
        return 0;
    const TValue* owner = luaH_getnum(const_cast<LuaTable*>(metatable), kOwnerSlot);
    return ttisnumber(owner) ? int(nvalue(owner)) : 0;
}

} // namespace

lua_State* weft_luau_newstate(size_t memory_limit)
{
    Vm* vm = new Vm();
    vm->memoryLimit = memory_limit;

    lua_State* L = lua_newstate(allocate, vm);
    if (!L)
    {
        delete vm;
        return nullptr;
    }

    lua_Callbacks* callbacks = lua_callbacks(L);
    callbacks->userdata = vm;
    callbacks->interrupt = interrupt;
    callbacks->onallocate = onAllocate;

    lua_pushcclosurek(L, tracebackHandler, "traceback", 0, nullptr);
    vm->tracebackRef = lua_ref(L, -1);
    lua_pop(L, 1);

    if (Luau::CodeGen::isSupported())
    {
        Luau::CodeGen::create(L);
        vm->native = true;
    }

    return L;
}

void weft_luau_close(lua_State* L)
{
    Vm* vm = vmOf(L);
    lua_close(L);
    delete vm;
}

void weft_luau_set_memory_limit(lua_State* L, size_t bytes)
{
    vmOf(L)->memoryLimit = bytes;
}

size_t weft_luau_memory_used(lua_State* L)
{
    return vmOf(L)->memoryUsed;
}

void weft_luau_set_category_limit(lua_State* L, int category, size_t bytes)
{
    if (category >= 0 && category < LUA_MEMORY_CATEGORIES)
        vmOf(L)->categoryLimit[category] = bytes;
}

void weft_luau_set_time_budget(lua_State* L, int milliseconds)
{
    vmOf(L)->defaultBudget = milliseconds;
}

void weft_luau_add_mutable_global(lua_State* L, const char* name)
{
    std::vector<std::string>& names = vmOf(L)->mutableGlobals;
    for (const std::string& known : names)
        if (known == name)
            return;
    names.push_back(name);
}

int weft_luau_native_enabled(lua_State* L)
{
    return vmOf(L)->native ? 1 : 0;
}

void weft_luau_pushfunction(lua_State* L, weft_luau_function fn, const char* debug_name, int nup)
{
    lua_pushlightuserdatatagged(L, reinterpret_cast<void*>(fn), 0);
    lua_insert(L, -(nup + 1));
    lua_pushcclosurek(L, trampoline, debug_name, nup + 1, nullptr);
}

weft_luau_result weft_luau_pcall(lua_State* L, int nargs, int nresults, int budget_milliseconds)
{
    Vm* vm = vmOf(L);

    int function = lua_gettop(L) - nargs;
    bool outermost = L->ci == L->base_ci;
    lua_rawgeti(L, LUA_REGISTRYINDEX, vm->tracebackRef);
    lua_insert(L, function);

    weft_luau_budget budget;
    enter(vm, &budget, budget_milliseconds);
    bool wasRunning = vm->luauRunning;
    vm->luauRunning = true;
    int status = lua_pcall(L, nargs, nresults, function);
    vm->luauRunning = wasRunning;
    if (outermost && L == vm->watched)
        vm->watchedReturned = true;
    weft_luau_result result = classify(vm, status);
    leave(vm, &budget);

    lua_remove(L, function);
    return result;
}

weft_luau_result weft_luau_resume(lua_State* L, lua_State* from, int nargs, int budget_milliseconds)
{
    Vm* vm = vmOf(L);

    weft_luau_budget budget;
    enter(vm, &budget, budget_milliseconds);
    bool wasRunning = vm->luauRunning;
    vm->luauRunning = true;
    int status = lua_resume(L, from, nargs);
    vm->luauRunning = wasRunning;
    if (status != LUA_YIELD && status != LUA_BREAK && L == vm->watched)
        vm->watchedReturned = true;
    if (status == LUA_ERRRUN && vm->errorHook && !expired(vm))
        vm->errorHook(L, 0);
    weft_luau_result result = classify(vm, status);
    leave(vm, &budget);

    return result;
}

weft_luau_result weft_luau_load(lua_State* L, const char* chunk_name, const char* source, size_t size, int env)
{
    lua_CompileOptions options = {};
    options.optimizationLevel = 1;
    options.debugLevel = 2; // names of locals and upvalues: the debugger shows them
    options.vectorCtor = "Vector3";
    options.vectorType = "Vector3";

    // `object.field` on a global would otherwise be resolved once, when the function loads, and never read again.
    Vm* vm = vmOf(L);
    std::vector<const char*> mutableGlobals;
    for (const std::string& name : vm->mutableGlobals)
        mutableGlobals.push_back(name.c_str());
    mutableGlobals.push_back(nullptr);
    options.mutableGlobals = mutableGlobals.data();

    size_t bytecodeSize = 0;
    char* bytecode = luau_compile(source, size, &options, &bytecodeSize);
    int status = luau_load(L, chunk_name, bytecode, bytecodeSize, env);
    free(bytecode);

    if (status != 0)
        return WEFT_LUAU_COMPILE_ERROR;

    if (vm->native)
        Luau::CodeGen::compile(L, -1, Luau::CodeGen::CodeGen_OnlyNativeModules);

    return WEFT_LUAU_OK;
}

void weft_luau_set_environment_owner(lua_State* L, int index, int owner)
{
    if (!lua_getmetatable(L, index))
        return;
    // A read-only metatable is kept with a cache of its metamethods, which only lua_setreadonly takes away and puts back.
    lua_setreadonly(L, -1, 0);
    lua_pushnumber(L, owner);
    lua_rawseti(L, -2, kOwnerSlot);
    lua_setreadonly(L, -1, 1);
    lua_pop(L, 1);
}

int weft_luau_function_owner(lua_State* L, int index)
{
    const TValue* value = luaA_toobject(L, index);
    return value && ttisfunction(value) ? ownerOf(clvalue(value)) : 0;
}

int weft_luau_caller_owner(lua_State* L)
{
    for (const CallInfo* ci = L->ci; ci > L->base_ci; ci--)
    {
        if (ttisfunction(ci->func) && !clvalue(ci->func)->isC)
        {
            if (int owner = ownerOf(clvalue(ci->func)))
                return owner;
            break;
        }
    }
    return int(reinterpret_cast<intptr_t>(lua_getthreaddata(L)));
}

void weft_luau_free(void* memory)
{
    free(memory);
}

void weft_luau_set_pause_hook(lua_State* L, weft_luau_pause_hook hook)
{
    vmOf(L)->pauseHook = hook;
}

void weft_luau_request_pause(lua_State* L)
{
    vmOf(L)->pauseRequested.store(true);
}

void weft_luau_set_error_hook(lua_State* L, weft_luau_error_hook hook)
{
    vmOf(L)->errorHook = hook;
}

void weft_luau_begin_budget(lua_State* L, weft_luau_budget* budget, int milliseconds)
{
    enter(vmOf(L), budget, milliseconds);
}

void weft_luau_end_budget(lua_State* L, weft_luau_budget* budget)
{
    leave(vmOf(L), budget);
}

void weft_luau_watch_return(lua_State* L)
{
    Vm* vm = vmOf(L);
    vm->watched = L;
    vm->watchedReturned = false;
}

int weft_luau_has_returned(lua_State* L)
{
    return vmOf(L)->watchedReturned ? 1 : 0;
}

int weft_luau_local_register(lua_State* L, int level, int n)
{
    if (unsigned(level) >= unsigned(L->ci - L->base_ci))
        return -1;

    CallInfo* ci = L->ci - level;
    if (!isLua(ci))
        return -1;

    Proto* p = clvalue(ci->func)->l.p;
    const LocVar* local = luaF_getlocal(p, n, pcRel(ci->savedpc, p));
    return local ? local->reg : -1;
}

void weft_luau_suspend(lua_State* L, weft_luau_suspension* state)
{
    Vm* vm = vmOf(L);
    state->budget = vm->budget;
    state->time = lua_clock();
    state->running = vm->luauRunning ? 1 : 0;
    vm->budget = nullptr;
    vm->luauRunning = false;
}

void weft_luau_restore(lua_State* L, const weft_luau_suspension* state)
{
    Vm* vm = vmOf(L);
    double stopped = lua_clock() - state->time;
    for (weft_luau_budget* budget = state->budget; budget; budget = budget->outer)
    {
        if (budget->deadline != 0)
            budget->deadline += stopped;
    }
    vm->budget = state->budget;
    vm->luauRunning = state->running != 0;
    vm->managedOverLimit = false;
}
