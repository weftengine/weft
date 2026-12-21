// Our C API over the Tracy client (weft_tracy.h). TracyClient.cpp is compiled into the same library, so there is one profiler in the process.
#include "weft_tracy.h"

#ifdef TRACY_ENABLE

#include "tracy/TracyC.h"
#include "common/TracyVersion.hpp"

#include <atomic>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <string>
#include <thread>
#include <unordered_map>

// Tracy calibrates its timer for a fifth of a second when it starts, so it is started on a thread of its own (TRACY_MANUAL_LIFETIME and TRACY_DELAYED_INIT: it does not start by itself when the library loads).
// Until it has started, every call below does nothing; it is never stopped, the process ending takes its threads with it.
static std::atomic<bool> s_ready{false};
static std::once_flag s_startOnce;
static thread_local char* t_pendingThreadName = nullptr;

// The program information, kept for the first call after Tracy started when it was given before.
static std::mutex s_infoLock;
static std::string s_appInfo;
static std::atomic<bool> s_appInfoPending{false};

static void start_tracy()
{
    std::call_once(s_startOnce, []
    {
        std::thread([]
        {
            ___tracy_startup_profiler();
            s_ready.store(true, std::memory_order_release);
        }).detach();
    });
}

// True once Tracy runs. A thread that named itself before that gets the name now.
static bool ready()
{
    if (!s_ready.load(std::memory_order_acquire))
    {
        return false;
    }
    if (t_pendingThreadName != nullptr)
    {
        ___tracy_set_thread_name(t_pendingThreadName);
        std::free(t_pendingThreadName);
        t_pendingThreadName = nullptr;
    }
    if (s_appInfoPending.load(std::memory_order_acquire))
    {
        std::lock_guard<std::mutex> guard(s_infoLock);
        if (s_appInfoPending.load(std::memory_order_acquire))
        {
            s_appInfoPending.store(false);
            ___tracy_emit_message_appinfo(s_appInfo.data(), s_appInfo.size());
        }
    }
    return true;
}

static const char* copy_text(const char* text, uint32_t length)
{
    char* copy = static_cast<char*>(std::malloc(length + 1));
    if (copy == nullptr)
    {
        return nullptr;
    }
    if (length != 0)
    {
        std::memcpy(copy, text, length);
    }
    copy[length] = 0;
    return copy;
}

static ___tracy_c_zone_context to_tracy(TrZone zone)
{
    ___tracy_c_zone_context context;
    std::memset(&context, 0, sizeof(context));
    context.id = zone.id;
    context.active = zone.active;
#ifdef TRACY_ON_DEMAND
    context.connectionId = zone.connection;
#endif
    return context;
}

int32_t tr_enabled(void)
{
    start_tracy();
    return 1;
}

int32_t tr_connected(void)
{
    return ready() ? ___tracy_connected() : 0;
}

int32_t tr_client_version(void)
{
    return tracy::Version::Major * 10000 + tracy::Version::Minor * 100 + tracy::Version::Patch;
}

uint64_t tr_site(const char* name, uint32_t nameLength, const char* file, uint32_t line, const char* function, uint32_t color)
{
    // Never freed: a zone can name its site at any time until the process ends, and a site is made once per place in the code.
    auto* site = static_cast<___tracy_source_location_data*>(std::calloc(1, sizeof(___tracy_source_location_data)));
    if (site == nullptr)
    {
        return 0;
    }
    site->name = name != nullptr ? copy_text(name, nameLength) : nullptr;
    site->function = function != nullptr ? copy_text(function, static_cast<uint32_t>(std::strlen(function))) : "";
    site->file = file != nullptr ? copy_text(file, static_cast<uint32_t>(std::strlen(file))) : "";
    site->line = line;
    site->color = color;
    return reinterpret_cast<uint64_t>(site);
}

uint64_t tr_name(const char* name, uint32_t nameLength)
{
    // The same text gives the same pointer: Tracy tells a plot or a frame set by it.
    static std::mutex lock;
    static std::unordered_map<std::string, const char*> names;
    std::string key(name != nullptr ? name : "", name != nullptr ? nameLength : 0);
    std::lock_guard<std::mutex> guard(lock);
    auto found = names.find(key);
    if (found != names.end())
    {
        return reinterpret_cast<uint64_t>(found->second);
    }
    const char* copy = copy_text(key.data(), static_cast<uint32_t>(key.size()));
    if (copy == nullptr)
    {
        return 0;
    }
    names.emplace(std::move(key), copy);
    return reinterpret_cast<uint64_t>(copy);
}

TrZone tr_zone_begin(uint64_t site)
{
    TrZone zone = {0, 0, 0};
    if (site == 0 || !ready())
    {
        return zone;
    }
    ___tracy_c_zone_context context = ___tracy_emit_zone_begin(reinterpret_cast<const ___tracy_source_location_data*>(site), 1);
    zone.id = context.id;
    zone.active = context.active;
#ifdef TRACY_ON_DEMAND
    zone.connection = context.connectionId;
#endif
    return zone;
}

void tr_zone_end(TrZone zone)
{
    if (zone.active != 0)
    {
        ___tracy_emit_zone_end(to_tracy(zone));
    }
}

void tr_zone_text(TrZone zone, const char* text, uint32_t length)
{
    if (zone.active != 0 && text != nullptr)
    {
        ___tracy_emit_zone_text(to_tracy(zone), text, length);
    }
}

void tr_zone_value(TrZone zone, uint64_t value)
{
    if (zone.active != 0)
    {
        ___tracy_emit_zone_value(to_tracy(zone), value);
    }
}

void tr_frame_mark(void)
{
    if (ready())
    {
        ___tracy_emit_frame_mark(nullptr);
    }
}

void tr_frame_mark_named(uint64_t name)
{
    if (name != 0 && ready())
    {
        ___tracy_emit_frame_mark(reinterpret_cast<const char*>(name));
    }
}

void tr_plot(uint64_t name, double value)
{
    if (name != 0 && ready())
    {
        ___tracy_emit_plot(reinterpret_cast<const char*>(name), value);
    }
}

void tr_plot_config(uint64_t name, int32_t format, int32_t step, int32_t fill, uint32_t color)
{
    if (name != 0 && ready())
    {
        ___tracy_emit_plot_config(reinterpret_cast<const char*>(name), format, step, fill, color);
    }
}

void tr_message(const char* text, uint32_t length, uint32_t color)
{
    if (text != nullptr && ready())
    {
        ___tracy_emit_logString(TracyMessageSeverityInfo, static_cast<int32_t>(color), 0, length, text);
    }
}

void tr_app_info(const char* text, uint32_t length)
{
    if (text == nullptr)
    {
        return;
    }
    // Written by the first call after Tracy has started when it has not (a program announces itself first thing).
    std::lock_guard<std::mutex> guard(s_infoLock);
    s_appInfo.assign(text, length);
    s_appInfoPending.store(true, std::memory_order_release);
}

void tr_thread_name(const char* name)
{
    if (name == nullptr)
    {
        return;
    }
    if (ready())
    {
        ___tracy_set_thread_name(name);
        return;
    }
    // Tracy is not running yet: the thread gets the name with its next call.
    std::free(t_pendingThreadName);
    t_pendingThreadName = static_cast<char*>(std::malloc(std::strlen(name) + 1));
    if (t_pendingThreadName != nullptr)
    {
        std::memcpy(t_pendingThreadName, name, std::strlen(name) + 1);
    }
}

static std::atomic<int32_t> s_gpuContexts{0};

int32_t tr_gpu_context(int64_t gpuTime, float period, const char* name)
{
    if (!ready())
    {
        return -1;
    }
    int32_t context = s_gpuContexts.fetch_add(1);
    if (context > 254)
    {
        return -1;
    }
    ___tracy_gpu_new_context_data created;
    std::memset(&created, 0, sizeof(created));
    created.gpuTime = gpuTime;
    created.period = period;
    created.context = static_cast<uint8_t>(context);
    created.flags = 0;
    created.type = 7; // tracy::GpuContextType::Custom
    ___tracy_emit_gpu_new_context(created);
    if (name != nullptr)
    {
        ___tracy_gpu_context_name_data named;
        named.context = static_cast<uint8_t>(context);
        named.name = name;
        named.len = static_cast<uint16_t>(std::strlen(name));
        ___tracy_emit_gpu_context_name(named);
    }
    return context;
}

void tr_gpu_zone_begin(int32_t context, uint64_t site, uint16_t query, int64_t ticks)
{
    if (context < 0 || context > 254 || site == 0 || !ready())
    {
        return;
    }
    // Tracy wants an allocated source location for a GPU zone (it frees it once it has been sent): made from the site's texts.
    const auto* data = reinterpret_cast<const ___tracy_source_location_data*>(site);
    uint64_t srcloc = data->name != nullptr
        ? ___tracy_alloc_srcloc_name(data->line, data->file, std::strlen(data->file), data->function, std::strlen(data->function), data->name, std::strlen(data->name), data->color)
        : ___tracy_alloc_srcloc(data->line, data->file, std::strlen(data->file), data->function, std::strlen(data->function), data->color);

    ___tracy_gpu_zone_begin_data begin;
    begin.srcloc = srcloc;
    begin.queryId = query;
    begin.context = static_cast<uint8_t>(context);
    ___tracy_emit_gpu_zone_begin_alloc(begin);
    ___tracy_gpu_time_data time;
    time.gpuTime = ticks;
    time.queryId = query;
    time.context = static_cast<uint8_t>(context);
    ___tracy_emit_gpu_time(time);
}

void tr_gpu_zone_end(int32_t context, uint16_t query, int64_t ticks)
{
    if (context < 0 || context > 254 || !ready())
    {
        return;
    }
    ___tracy_gpu_zone_end_data end;
    end.queryId = query;
    end.context = static_cast<uint8_t>(context);
    ___tracy_emit_gpu_zone_end(end);
    ___tracy_gpu_time_data time;
    time.gpuTime = ticks;
    time.queryId = query;
    time.context = static_cast<uint8_t>(context);
    ___tracy_emit_gpu_time(time);
}

#else // profiling is off: every function does nothing

int32_t tr_enabled(void) { return 0; }
int32_t tr_connected(void) { return 0; }
int32_t tr_client_version(void) { return 0; }
uint64_t tr_site(const char*, uint32_t, const char*, uint32_t, const char*, uint32_t) { return 0; }
uint64_t tr_name(const char*, uint32_t) { return 0; }
TrZone tr_zone_begin(uint64_t) { TrZone zone = {0, 0, 0}; return zone; }
void tr_zone_end(TrZone) {}
void tr_zone_text(TrZone, const char*, uint32_t) {}
void tr_zone_value(TrZone, uint64_t) {}
void tr_frame_mark(void) {}
void tr_frame_mark_named(uint64_t) {}
void tr_plot(uint64_t, double) {}
void tr_plot_config(uint64_t, int32_t, int32_t, int32_t, uint32_t) {}
void tr_message(const char*, uint32_t, uint32_t) {}
void tr_app_info(const char*, uint32_t) {}
void tr_thread_name(const char*) {}
int32_t tr_gpu_context(int64_t, float, const char*) { return -1; }
void tr_gpu_zone_begin(int32_t, uint64_t, uint16_t, int64_t) {}
void tr_gpu_zone_end(int32_t, uint16_t, int64_t) {}

#endif
