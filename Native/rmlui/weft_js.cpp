// JavaScript in pages: see weft_js.h.
//
// Who keeps what alive. A DOM node is a JavaScript object that watches its element (an observer pointer); the element is never owned by the page's tree and by JavaScript at once. The nodes of one tree form a
// group: a group object holds them all and each of them holds the group, so that any one that a script can still reach keeps the others, and the fields that scripts put on them. The page holds the group
// of what is in its document. A tree that a script took out, or made and never put in, is held by nothing else: the collector frees it together with its elements.

#include "weft_js.h"
#include "weft_calc.h"
#include "weft_scripts.h"

#include <algorithm>
#include <cfloat>
#include <chrono>
#include <cmath>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <map>
#include <memory>
#include <optional>
#include <set>
#include <string_view>
#include <unordered_map>
#include <vector>

#if defined(__APPLE__)
#include <malloc/malloc.h>
#else
#include <malloc.h>
#endif

#include <RmlUi/Core.h>
#include <RmlUi/Core/ElementText.h>
#include <RmlUi/Core/Elements/ElementFormControl.h>
#include <RmlUi/Core/Elements/ElementFormControlInput.h>
#include <RmlUi/Core/Elements/ElementFormControlSelect.h>
#include <RmlUi/Core/Elements/ElementFormControlTextArea.h>
#include <RmlUi/Core/EventInstancer.h>

#include <quickjs.h>

namespace weft::js
{
namespace
{
    constexpr size_t kMaxNodeUnits = 50000;    // elements of a page, one more for each KiB of text or attribute a script writes
    constexpr size_t kMaxTreeDepth = 256;      // as deep as the HTML reader lets a page nest: RmlUi recurses per level
    constexpr size_t kMaxText = 1024 * 1024;   // a string given to the DOM, and a posted value
    constexpr size_t kMaxSelector = 512;
    constexpr size_t kMaxSource = 4 * 1024 * 1024;
    constexpr int kMaxJsonDepth = 64;
    constexpr int kMaxEntries = 8;             // entries inside one another: an event handler that causes an event
    constexpr int kMaxDispatchDepth = 16;      // nested dispatchEvent calls inside one entry
    constexpr int kMaxStrikes = 3;
    constexpr int kMaxVarArgs = 4096;          // arguments accepted by append/prepend/before/after/replaceWith/replaceChildren
    constexpr size_t kMaxTimers = 4096;
    constexpr size_t kMaxListeners = 50000;
    constexpr size_t kMaxLogged = 100;
    constexpr int kMaxConsole = 100;           // messages of one entry
    constexpr size_t kBigAllocation = 64 * 1024; // refused once the time is up: built-ins that do not look at the time still allocate
    constexpr int kMaxSlowFrames = 600;          // frames, more of them than not, in which a mod's pages had work left over
    constexpr size_t kMaxWaiting = 1024;         // messages that wait for a later frame
    constexpr size_t kMaxWaitingBytes = 4 * 1024 * 1024;

    uint64_t g_memoryLimit = 64 * 1024 * 1024;
    uint32_t g_stackLimit = 512 * 1024;
    double g_timeLimit = 50.0;
    double g_frameTime = 8.0; // half of a frame at 60 frames a second, for each owner

    double g_hostTime = 0; // spent in the handlers of the host that pages posted to
    int g_entries = 0;
    char* g_stackTop = nullptr; // of the outermost entry: all entries inside one another share one stack budget

    double Now() { return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now().time_since_epoch()).count(); }

    double GameSeconds() { return Rml::GetSystemInterface()->GetElapsedTime(); }

    JSClassID g_nodeClass = 0, g_groupClass = 0, g_eventClass = 0, g_styleClass = 0, g_computedStyleClass = 0, g_classListClass = 0, g_datasetClass = 0;
    JSClassID g_abortControllerClass = 0, g_abortSignalClass = 0;

    enum SyntheticKind { kSynEnter, kSynLeave, kSynContextMenu, kSynFocusIn, kSynFocusOut, kSynInput, kSynChange, kSyntheticCount };

    struct NodeData;
    struct Listening;

    // Watches events on the page's document to synthesize DOM events that RmlUi does not emit directly.
    struct SyntheticListener final : public Rml::EventListener
    {
        Page* page = nullptr;
        void ProcessEvent(Rml::Event& event) override;
        void OnDetach(Rml::Element*) override;
    };

    // ---- The events of RmlUi, numbered: one object in JavaScript for one event, however many elements it passes ----

    struct NumberedEvent final : public Rml::Event
    {
        NumberedEvent(Rml::Element* target, Rml::EventId id, const Rml::String& type, const Rml::Dictionary& parameters, bool interruptible)
            : Rml::Event(target, id, type, parameters, interruptible), serial(++count) {}

        uint64_t serial;
        static uint64_t count;
    };

    uint64_t NumberedEvent::count = 0;

    // Active RmlUi user-input events currently on the stack, matched by event serial and cleaned up in ReleaseEvent even when StopPropagation() is called.
    struct ActiveUserInput
    {
        uint64_t serial = 0;
        Rml::ObserverPtr<Rml::Element> control;
    };

    std::vector<ActiveUserInput> g_userInputs;

    // Active checkbox/radio click events so JS listeners see the browser's pre-clicked .checked state without changing RmlUi or Luau.
    struct PendingClick
    {
        uint64_t serial = 0;
        Page* page = nullptr;
        Rml::ObserverPtr<Rml::Element> target;
        Rml::ObserverPtr<Rml::Element> prevRadio;
        bool isRadio = false;
        bool oldChecked = false;
        bool newChecked = false;
        bool wroteChecked = false;
        bool stopped = false;
        bool finished = false;
    };

    std::vector<PendingClick> g_clickToggles;

    struct NumberedEventInstancer final : public Rml::EventInstancer
    {
        Rml::EventPtr InstanceEvent(Rml::Element* target, Rml::EventId id, const Rml::String& type, const Rml::Dictionary& parameters, bool interruptible) override
        {
            return Rml::EventPtr(new NumberedEvent(target, id, type, parameters, interruptible));
        }

        void ReleaseEvent(Rml::Event* event) override
        {
            if (!g_userInputs.empty() || !g_clickToggles.empty())
                if (auto* numbered = dynamic_cast<NumberedEvent*>(event))
                {
                    if (!g_userInputs.empty())
                        g_userInputs.erase(std::remove_if(g_userInputs.begin(), g_userInputs.end(),
                            [numbered](const ActiveUserInput& in) { return in.serial == numbered->serial; }), g_userInputs.end());
                    if (!g_clickToggles.empty())
                        g_clickToggles.erase(std::remove_if(g_clickToggles.begin(), g_clickToggles.end(),
                            [numbered](const PendingClick& c) { return c.serial == numbered->serial; }), g_clickToggles.end());
                }
            delete event;
        }
        void Release() override {}
    };

    NumberedEventInstancer g_eventInstancer;

    // ---- What a page keeps ----

    struct RmlListener final : public Rml::EventListener
    {
        NodeData* node = nullptr;
        Listening* listening = nullptr;

        void ProcessEvent(Rml::Event& event) override;
        void OnDetach(Rml::Element*) override;
    };

    struct Callback
    {
        uint64_t id;
        JSValue function;
        bool once;
        bool handler; // the on<name> property
        bool windowHandler;
        bool passive;
    };

    // The callbacks of one element for one type of event and one phase.
    struct Listening
    {
        std::string type;
        bool capture = false;
        RmlListener* rml = nullptr;
        int dispatching = 0;
        std::vector<Callback> callbacks;
    };

    struct NodeData
    {
        Page* page = nullptr;
        Rml::Element* key = nullptr;
        Rml::ObserverPtr<Rml::Element> element;
        Rml::ElementPtr owned; // the root of a tree that is in no document
        JSValue self;          // not counted: the group counts it
        JSValue group;
        JSValue style;
        JSValue classList;
        JSValue dataset;
        std::vector<std::unique_ptr<Listening>> listening;
        std::string data;      // of a comment, which RmlUi does not have: an empty text stands for it
        std::map<std::string, size_t> customStyleUnits; // charged units for JS-set --* properties (RmlUi exposes no iterator for them)
        bool comment = false;
        bool fragment = false;
    };

    struct AbortBinding
    {
        Rml::ObserverPtr<Rml::Element> element;
        std::string type;
        bool capture = false;
        uint64_t callbackId = 0;
    };

    struct AbortListener
    {
        uint64_t id = 0;
        JSValue function;
        bool once = false;
    };

    struct AbortSignalData
    {
        Page* page = nullptr;
        bool aborted = false;
        JSValue reason;
        JSValue onabort;
        uint64_t nextId = 1;
        std::vector<AbortListener> listeners;
        std::vector<AbortBinding> bindings;
    };

    struct AbortControllerData
    {
        JSValue signal;
    };

    struct Group
    {
        Rml::Element* root = nullptr; // null for the document's
        std::unordered_map<NodeData*, JSValue> members;
    };

    struct Timer
    {
        double due = 0;      // seconds of the game
        double interval = -1; // milliseconds; negative for one that runs once
        bool frame = false;
        JSValue function;
        std::vector<JSValue> arguments;
    };

    // The pages of one owner, the game or one mod (a writer: weft_scripts.h), share a time for each frame. What they take
    // over it they pay back before their timers and messages run again.
    struct Owner
    {
        double used = 0;    // milliseconds, of this frame and what is owed from before
        int slow = 0;
        bool waited = false; // something was put off in this frame
        bool told = false;
        bool off = false;
    };

    std::unordered_map<uint32_t, Owner> g_owners;

    struct EventData
    {
        Rml::Event* event = nullptr; // while its listeners run
        bool prevented = false;
        bool stopped = false;            // immediately
        bool propagationStopped = false;
        bool bubbles = false;
        bool cancelable = false;
        bool composed = false;
        bool trusted = false;
        bool dispatching = false;
        bool inPassive = false;
        bool targetCapRan = false;
        bool targetBubRan = false;
    };
}

struct Page
{
    Rml::ElementDocument* document = nullptr;
    Rml::ObserverPtr<Rml::Element> alive;
    uint32_t writer = 0;
    std::string url;
    JSRuntime* runtime = nullptr;
    JSContext* context = nullptr;

    std::unordered_map<Rml::Element*, NodeData*> nodes;
    JSValue group;    // what is in the document
    JSValue documentObject;
    JSValue fragmentProto;
    JSValue textProto;
    JSValue commentProto;
    JSValue htmlElementProto;
    std::unordered_map<std::string, JSValue> tagProtos;
    JSValue customEventProto;
    std::map<uint32_t, Timer> timers;
    uint32_t nextTimer = 1;
    std::map<std::string, JSValue> posted; // game.on
    std::vector<std::pair<uint64_t, JSValue>> events;
    std::deque<std::pair<std::string, std::string>> waiting; // messages: name, JSON
    size_t waitingBytes = 0;
    std::vector<std::pair<JSValue, JSValue>> rejections; // promise, reason
    std::vector<Rml::ElementPtr> graveyard;
    std::set<std::string> logged;

    std::vector<std::pair<std::string, SyntheticListener*>> synthetic;
    size_t syntheticCounts[kSyntheticCount] = {};
    std::vector<Rml::ObserverPtr<Rml::Element>> entered; // currently hovered elements for mouseenter/mouseleave
    std::vector<Rml::Element*> suppressedChanges;        // elements whose value/checked/selected is being set by JS
    Rml::ObserverPtr<Rml::Element> heldRange;            // range slider whose increment/decrement arrow is held down
    Rml::ObserverPtr<Rml::Element> focusedControl;
    std::string focusedValue;
    Rml::ObserverPtr<Rml::Element> lastFocused;
    bool enterLeaveSeeded = false;

    size_t listeners = 0;
    size_t abortBindings = 0;
    uint64_t nextCallback = 1;
    size_t units = 0;        // an estimate of the nodes there are (see Charge)
    size_t detached = 0;     // since the last collection
    size_t touched = 0;      // since the last sweep

    int depth = 0;
    int pins = 0;
    int dispatchDepth = 0;
    double deadline = 0;
    bool timedOut = false;
    bool outOfMemory = false;
    int strikes = 0;
    int consoleLeft = kMaxConsole;
    double timeLimit = 50.0;
    uint64_t memoryLimit = 0;
    bool off = false;       // its scripts no longer run
    bool destroyed = false; // the document is gone
};

namespace
{
    Page* PageOf(JSContext* context) { return static_cast<Page*>(JS_GetContextOpaque(context)); }

    void LogOnce(Page& page, Rml::Log::Type type, const std::string& message)
    {
        if (page.logged.size() < kMaxLogged && page.logged.insert(message).second)
            Rml::Log::Message(type, "%s", message.c_str());
    }

    void Error(Page& page, const std::string& message) { LogOnce(page, Rml::Log::LT_ERROR, page.url + ": " + message); }

    // Counts the time of one timer or message, with its microtasks and the events it causes, for the owner of the page: not the time of the host's handlers.
    // Owed is at most what one entry at its limit leaves, so that nothing waits long for what was spent long ago.
    class Share
    {
    public:
        explicit Share(const Page& page) : owner(g_owners[page.writer]), start(Now()), host(g_hostTime) {}
        ~Share() { owner.used = std::min(owner.used + std::max(0.0, Now() - start - (g_hostTime - host)), g_timeLimit + g_frameTime); }
        Share(const Share&) = delete;
        Share& operator=(const Share&) = delete;

    private:
        Owner& owner; // references into an unordered_map stay when others are added
        double start, host;
    };

    // Whether the owner of the page has time left in the frame for another timer or message.
    bool HasTimeInFrame(Page& page)
    {
        Owner& owner = g_owners[page.writer];
        if (owner.used < g_frameTime)
            return true;
        owner.waited = true;
        if (!owner.told)
        {
            owner.told = true;
            Rml::Log::Message(Rml::Log::LT_WARNING, "%s: the scripts of the pages of %s took more than %g ms of the frame: what is left runs in later frames",
                page.url.c_str(), page.writer == 0 ? "the game" : "this mod", g_frameTime);
        }

        return false;
    }

    bool Expired(Page& page)
    {
        if (page.depth > 0 && Now() > page.deadline)
            page.timedOut = true;
        return page.timedOut || page.destroyed || !page.alive || page.off;
    }

    JSValue ThrowInterrupted(JSContext* context)
    {
        JS_ThrowInternalError(context, "interrupted");
        JSValue error = JS_GetException(context);
        JS_SetUncatchableError(context, error);
        return JS_Throw(context, error);
    }

    // ---- Memory ----

    size_t UsableSize(const void* pointer)
    {
#if defined(__APPLE__)
        return malloc_size(pointer);
#elif defined(_WIN32)
        return _msize(const_cast<void*>(pointer));
#else
        return malloc_usable_size(const_cast<void*>(pointer));
#endif
    }

    bool Refused(void* opaque, size_t size)
    {
        Page* page = static_cast<Page*>(opaque);
        return size >= kBigAllocation && Expired(*page);
    }

    void* Allocate(void* opaque, size_t size) { return Refused(opaque, size) ? nullptr : std::malloc(size); }
    void* AllocateZeroed(void* opaque, size_t count, size_t size) { return Refused(opaque, count * size) ? nullptr : std::calloc(count, size); }
    void* Reallocate(void* opaque, void* pointer, size_t size) { return Refused(opaque, size) ? nullptr : std::realloc(pointer, size); }
    void Free(void*, void* pointer) { std::free(pointer); }

    const JSMallocFunctions g_allocator = { AllocateZeroed, Allocate, Free, Reallocate, UsableSize };

    int Interrupt(JSContext*, void* opaque) { return Expired(*static_cast<Page*>(opaque)) ? 1 : 0; }

    // ---- Errors ----

    std::string Text(JSContext* context, JSValueConst value)
    {
        size_t length = 0;
        const char* text = JS_ToCStringLen(context, &length, value);
        if (text == nullptr)
        {
            JS_FreeValue(context, JS_GetException(context));
            return "?";
        }

        std::string result(text, std::min<size_t>(length, 2000));
        JS_FreeCString(context, text);
        return result;
    }

    // "file:line" of the first frame of a stack that has one.
    std::string PlaceOf(const std::string& stack)
    {
        for (size_t start = 0; start < stack.size();)
        {
            size_t end = stack.find('\n', start);
            if (end == std::string::npos)
                end = stack.size();
            std::string line = stack.substr(start, end - start);
            start = end + 1;
            if (!line.empty() && line.back() == ')')
            {
                line.pop_back();
                size_t open = line.rfind('(');
                line = open == std::string::npos ? "" : line.substr(open + 1);
            }
            else if (size_t at = line.find("at "); at != std::string::npos)
                line = line.substr(at + 3);
            size_t column = line.rfind(':');
            if (column == std::string::npos || column == 0 || line.rfind(':', column - 1) == std::string::npos)
                continue;
            return line.substr(0, column);
        }

        return "";
    }

    void ReportError(Page& page, JSValueConst error)
    {
        JSContext* context = page.context;
        std::string message = JS_IsNull(error) ? "InternalError: out of memory" : Text(context, error);
        std::string place;
        if (JS_IsError(error))
        {
            JSValue stack = JS_GetPropertyStr(context, error, "stack");
            if (JS_IsString(stack))
                place = PlaceOf(Text(context, stack));
            else
                JS_FreeValue(context, JS_GetException(context));
            JS_FreeValue(context, stack);
        }

        // Only the engine's own are a strike: a script may throw what it likes.
        if (message == "InternalError: out of memory")
        {
            page.outOfMemory = true;
            message = "out of memory: the scripts of a page may use " + std::to_string(page.memoryLimit / (1024 * 1024)) + " MiB";
        }
        else if (page.timedOut && (message == "InternalError: interrupted" || (JS_IsUncatchableError(error) && message == "interrupted")))
            message = "stopped: it ran for more than " + std::to_string((int)page.timeLimit) + " ms";
        Error(page, "a script failed: " + (place.empty() ? "" : place + ": ") + message);
    }

    void ReportException(Page& page)
    {
        JSValue error = JS_GetException(page.context);
        ReportError(page, error);
        JS_FreeValue(page.context, error);
    }

    void RejectionTracker(JSContext* context, JSValueConst promise, JSValueConst reason, bool isHandled, void* opaque)
    {
        Page& page = *static_cast<Page*>(opaque);
        for (size_t i = 0; i < page.rejections.size(); i++)
        {
            if (JS_VALUE_GET_PTR(page.rejections[i].first) != JS_VALUE_GET_PTR(promise))
                continue;
            if (isHandled)
            {
                JS_FreeValue(context, page.rejections[i].first);
                JS_FreeValue(context, page.rejections[i].second);
                page.rejections.erase(page.rejections.begin() + (std::ptrdiff_t)i);
            }

            return;
        }

        if (!isHandled && page.rejections.size() < 16)
            page.rejections.emplace_back(JS_DupValue(context, promise), JS_DupValue(context, reason));
    }

    // ---- The elements as a script sees them (shared with weft_rmlui.cpp) ----

    using weft::Container;
    using weft::CssName;
    using weft::DepthOf;
    using weft::FindById;
    using weft::HeightOf;
    using weft::IsText;
    using weft::Lower;
    using weft::ParentOf;
    using weft::SelectBox;
    using weft::SetAttributeOf;

    size_t ByteUnits(size_t bytes) { return (bytes + 1023) / 1024; }

    NodeData* Found(Page& page, Rml::Element* element);

    size_t UnitsOf(Page& page, Rml::Element* element)
    {
        size_t units = 1;
        if (NodeData* node = Found(page, element))
        {
            if (node->comment)
                units += ByteUnits(node->data.size());
            for (const auto& [name, propUnits] : node->customStyleUnits)
                units += propUnits;
        }

        if (auto* text = rmlui_dynamic_cast<Rml::ElementText*>(element))
            units += ByteUnits(text->GetText().size());
        for (const auto& [name, value] : element->GetAttributes())
        {
            if (value.GetType() == Rml::Variant::STRING)
                units += std::max<size_t>(1, ByteUnits(name.size() + value.Get<Rml::String>().size()));
            else
                units += 1;
        }

        for (const auto& [id, prop] : element->GetLocalStyleProperties())
        {
            units += 1;
            if (prop.value.GetType() == Rml::Variant::STRING)
                units += ByteUnits(prop.value.Get<Rml::String>().size());
        }

        for (int i = 0; i < element->GetNumChildren(); i++)
            units += UnitsOf(page, element->GetChild(i));
        return units;
    }

    NodeData* Found(Page& page, Rml::Element* element)
    {
        auto found = page.nodes.find(element);
        return found != page.nodes.end() && found->second->element.get() == element ? found->second : nullptr;
    }

    // ---- Groups ----

    Group* GroupData(JSValueConst group) { return static_cast<Group*>(JS_GetOpaque(group, g_groupClass)); }

    JSValue NewGroup(Page& page, Rml::Element* root)
    {
        JSValue group = JS_NewObjectClass(page.context, (int)g_groupClass);
        if (!JS_IsException(group))
            JS_SetOpaque(group, new Group{ root, {} });
        return group;
    }

    // Moves a node into a group (the caller holds the node and the group).
    void Join(Page& page, NodeData* node, JSValueConst group)
    {
        if (JS_VALUE_GET_PTR(node->group) == JS_VALUE_GET_PTR(group))
            return;
        GroupData(group)->members.emplace(node, JS_DupValue(page.context, node->self));
        JSValue old = node->group;
        node->group = JS_DupValue(page.context, group);
        Group* before = GroupData(old);
        auto found = before->members.find(node);
        if (found != before->members.end())
        {
            JSValue held = found->second;
            before->members.erase(found);
            JS_FreeValue(page.context, held);
        }

        JS_FreeValue(page.context, old);
    }

    // The group of the tree the element is in now, counted for the caller.
    JSValue GroupFor(Page& page, Rml::Element* element)
    {
        Rml::Element* top = element;
        while (top->GetParentNode() != nullptr && top != page.document)
            top = top->GetParentNode();
        if (top != page.document)
        {
            if (NodeData* root = Found(page, top); root != nullptr && root->owned)
            {
                if (GroupData(root->group)->root == top)
                    return JS_DupValue(page.context, root->group);
                return NewGroup(page, top);
            }
        }

        return JS_DupValue(page.context, page.group);
    }

    void Collect(Page& page, Rml::Element* element, std::vector<std::pair<NodeData*, JSValue>>& found)
    {
        if (NodeData* node = Found(page, element))
            found.emplace_back(node, node->self);
        for (int i = 0; i < element->GetNumChildren(true); i++)
            Collect(page, element->GetChild(i), found);
    }

    // After an element moved: its nodes go to the group of the tree it is in.
    void Regroup(Page& page, Rml::Element* element)
    {
        std::vector<std::pair<NodeData*, JSValue>> found;
        Collect(page, element, found);
        if (found.empty())
            return;
        for (auto& [node, self] : found)
            JS_DupValue(page.context, self); // no group may let go of one before it has moved
        JSValue group = GroupFor(page, element);
        if (!JS_IsException(group))
            for (auto& [node, self] : found)
                Join(page, node, group);
        JS_FreeValue(page.context, group);
        for (auto& [node, self] : found)
            JS_FreeValue(page.context, self);
    }

    // Lets go of the nodes whose elements are gone.
    void Sweep(Page& page)
    {
        page.touched = 0;
        std::vector<std::pair<NodeData*, JSValue>> gone;
        for (auto it = page.nodes.begin(); it != page.nodes.end();)
        {
            if (it->second->element.get() != it->first)
            {
                gone.emplace_back(it->second, JS_DupValue(page.context, it->second->self));
                it = page.nodes.erase(it);
            }
            else
                ++it;
        }

        for (auto& [node, self] : gone)
        {
            Group* group = GroupData(node->group);
            if (auto found = group->members.find(node); found != group->members.end())
            {
                JSValue held = found->second;
                group->members.erase(found);
                JS_FreeValue(page.context, held);
            }

            JS_FreeValue(page.context, self);
        }
    }

    void CollectGarbage(Page& page)
    {
        page.detached = 0;
        JS_RunGC(page.runtime);
        page.graveyard.clear();
    }

    // Counts what a script is about to make against the page's limit. The count only grows as things are made; when it is full, what there is now is counted again.
    bool Charge(Page& page, size_t units)
    {
        page.units += units;
        if (page.units <= kMaxNodeUnits)
            return true;
        CollectGarbage(page);
        size_t live = UnitsOf(page, page.document);
        for (const auto& [element, node] : page.nodes)
            if (node->owned && node->element.get() == element)
                live += UnitsOf(page, element);
        page.units = live + units;
        // Some room has to be left, or every new element would count them all again.
        if (page.units <= kMaxNodeUnits - kMaxNodeUnits / 10)
            return true;
        page.units = live;
        JS_ThrowRangeError(page.context, "the page has too many elements (%d)", (int)kMaxNodeUnits);
        return false;
    }

    // ---- Nodes ----

    // Forward declarations for synthetic events.
    int SyntheticIndex(const std::string& type);

    JSValue NewNodeObject(Page& page, Rml::Element* element, bool isFragment = false, bool isComment = false);

    // The node of an element: the same object each time.
    JSValue Wrap(Page& page, Rml::Element* element)
    {
        if (element == nullptr || IsContextRoot(element))
            return JS_NULL;
        if (element->GetTagName() == "selectbox" && element->GetParentNode() != nullptr && SelectBox(element->GetParentNode()) == element)
            element = element->GetParentNode();
        auto found = page.nodes.find(element);
        if (found != page.nodes.end())
        {
            if (found->second->element.get() == element)
                return JS_DupValue(page.context, found->second->self);
            // Another element has the address of one that is gone.
            Sweep(page);
        }

        return NewNodeObject(page, element);
    }

    JSValue NewNodeObject(Page& page, Rml::Element* element, bool isFragment, bool isComment)
    {
        JSContext* context = page.context;
        JSValue prototype;
        if (isFragment)
            prototype = JS_DupValue(context, page.fragmentProto);
        else if (isComment)
            prototype = JS_DupValue(context, page.commentProto);
        else if (rmlui_dynamic_cast<Rml::ElementText*>(element) != nullptr)
            prototype = JS_DupValue(context, page.textProto);
        else
        {
            auto found = page.tagProtos.find(element->GetTagName());
            prototype = JS_DupValue(context, found != page.tagProtos.end() ? found->second : page.htmlElementProto);
        }

        JSValue object = JS_NewObjectProtoClass(context, prototype, g_nodeClass);
        JS_FreeValue(context, prototype);
        if (JS_IsException(object))
            return object;

        auto* node = new NodeData();
        node->page = &page;
        node->key = element;
        node->element = element->GetObserverPtr();
        node->self = object;
        node->group = node->style = node->classList = node->dataset = JS_UNDEFINED;
        node->fragment = isFragment;
        JS_SetOpaque(object, node);

        JSValue group = GroupFor(page, element);
        if (JS_IsException(group))
        {
            JS_FreeValue(context, object);
            return group;
        }

        GroupData(group)->members.emplace(node, JS_DupValue(context, object));
        node->group = group;
        page.nodes[element] = node;
        page.touched++;
        return object;
    }

    // A node that was just made, which its object owns until a script puts it somewhere.
    JSValue Adopt(Page& page, Rml::ElementPtr owned, bool isFragment = false, bool isComment = false)
    {
        Rml::Element* element = owned.get();
        if (element == nullptr)
            return JS_ThrowInternalError(page.context, "no element could be made");
        JSValue object = NewNodeObject(page, element, isFragment, isComment); // in the document's group, for a moment
        if (JS_IsException(object))
            return object;
        auto* node = static_cast<NodeData*>(JS_GetOpaque(object, g_nodeClass));
        node->owned = std::move(owned);
        Regroup(page, element);
        page.detached++;
        return object;
    }

    void NodeFinalizer(JSRuntime* runtime, JSValueConst value)
    {
        auto* node = static_cast<NodeData*>(JS_GetOpaque(value, g_nodeClass));
        if (node == nullptr)
            return;
        Page& page = *node->page;
        for (auto& listening : node->listening)
        {
            if (listening->rml != nullptr)
            {
                listening->rml->node = nullptr;
                listening->rml->listening = nullptr;
            }

            if (int syn = SyntheticIndex(listening->type); syn >= 0 && page.syntheticCounts[syn] >= listening->callbacks.size())
                page.syntheticCounts[syn] -= listening->callbacks.size();
            for (Callback& callback : listening->callbacks)
                JS_FreeValueRT(runtime, callback.function);
            page.listeners -= listening->callbacks.size();
        }

        JS_FreeValueRT(runtime, node->style);
        JS_FreeValueRT(runtime, node->classList);
        JS_FreeValueRT(runtime, node->dataset);
        JS_FreeValueRT(runtime, node->group);
        if (node->owned)
            page.graveyard.push_back(std::move(node->owned)); // not destroyed here: that detaches listeners, inside the collector
        if (auto found = page.nodes.find(node->key); found != page.nodes.end() && found->second == node)
            page.nodes.erase(found);
        delete node;
    }

    void NodeMark(JSRuntime* runtime, JSValueConst value, JS_MarkFunc* mark)
    {
        auto* node = static_cast<NodeData*>(JS_GetOpaque(value, g_nodeClass));
        if (node == nullptr)
            return;
        JS_MarkValue(runtime, node->group, mark);
        JS_MarkValue(runtime, node->style, mark);
        JS_MarkValue(runtime, node->classList, mark);
        JS_MarkValue(runtime, node->dataset, mark);
        for (const auto& listening : node->listening)
            for (const Callback& callback : listening->callbacks)
                JS_MarkValue(runtime, callback.function, mark);
    }

    void GroupFinalizer(JSRuntime* runtime, JSValueConst value)
    {
        try
        {
            auto* group = static_cast<Group*>(JS_GetOpaque(value, g_groupClass));
            if (group == nullptr)
                return;
            std::unordered_map<NodeData*, JSValue> members = std::move(group->members);
            delete group;
            for (auto& [node, self] : members)
                JS_FreeValueRT(runtime, self);
        }
        catch (...)
        {
        }
    }

    void GroupMark(JSRuntime* runtime, JSValueConst value, JS_MarkFunc* mark)
    {
        if (auto* group = static_cast<Group*>(JS_GetOpaque(value, g_groupClass)))
            for (const auto& [node, self] : group->members)
                JS_MarkValue(runtime, self, mark);
    }

    // ---- What a function of the DOM is called on ----

    // The element of a node, which may be gone, or taken into another page by another script.
    Rml::Element* ElementOf(Page& page, NodeData* node)
    {
        Rml::Element* element = node->element.get();
        if (element == nullptr)
            return nullptr;
        for (Rml::Element* e = element; e != nullptr; e = e->GetParentNode())
        {
            if (e == page.document)
                break;
            if (rmlui_dynamic_cast<Rml::ElementDocument*>(e) != nullptr)
                return nullptr;
        }

        return element;
    }

    struct Self
    {
        Page* page;
        NodeData* node = nullptr;
        Rml::Element* element = nullptr;

        // Throws when the value is no node, its element is gone, or the page's time is up (a built-in that calls the DOM in a loop looks at the time too).
        Self(JSContext* context, JSValueConst value) : page(PageOf(context))
        {
            if (Expired(*page))
            {
                ThrowInterrupted(context);
                return;
            }

            node = static_cast<NodeData*>(JS_GetOpaque(value, g_nodeClass));
            if (node == nullptr)
            {
                JS_ThrowTypeError(context, "not a node of the page");
                return;
            }

            element = ElementOf(*page, node);
            if (element == nullptr)
                JS_ThrowTypeError(context, "the element is gone");
        }

        explicit operator bool() const { return element != nullptr; }
    };

    bool StringOf(JSContext* context, JSValueConst value, std::string& into, size_t limit = kMaxText)
    {
        size_t length = 0;
        const char* text = JS_ToCStringLen(context, &length, value);
        if (text == nullptr)
            return false;
        if (length > limit)
        {
            JS_FreeCString(context, text);
            JS_ThrowRangeError(context, "the string is longer than the page may give the document");
            return false;
        }

        into.assign(text, length);
        JS_FreeCString(context, text);
        return true;
    }

    JSValue String(JSContext* context, const std::string& text) { return JS_NewStringLen(context, text.data(), text.size()); }

#define SELF() Self self(context, thisValue); if (!self) return JS_EXCEPTION
#define STRING(name, value) std::string name; if (!StringOf(context, value, name)) return JS_EXCEPTION
    // What a conversion ran (a toString of the script's) may have removed the element.
#define STILL() if (self.node->element.get() != self.element) return JS_ThrowTypeError(context, "the element is gone")
#define ARGUMENT(i) (argc > (i) ? argv[i] : JS_UNDEFINED)

    using Function = JSValue (*)(JSContext*, JSValueConst, int, JSValueConst*);

    bool InDocument(Page& page, Rml::Element* element)
    {
        for (Rml::Element* e = element; e != nullptr; e = e->GetParentNode())
            if (e == page.document)
                return true;
        return false;
    }

    bool IsTextEntryControl(const Rml::Element* element)
    {
        if (rmlui_dynamic_cast<const Rml::ElementFormControlTextArea*>(element) != nullptr)
            return true;
        if (rmlui_dynamic_cast<const Rml::ElementFormControlInput*>(element) != nullptr)
        {
            std::string type = element->GetAttribute<Rml::String>("type", "text");
            for (char& c : type)
                if (c >= 'A' && c <= 'Z')
                    c = (char)(c - 'A' + 'a');
            return type.empty() || type == "text" || type == "password";
        }

        return false;
    }

    Rml::Element* PublicNode(Rml::Element* element)
    {
        if (element == nullptr || IsContextRoot(element))
            return nullptr;
        while (element != nullptr && IsPartOfControl(element))
            element = element->GetParentNode();
        if (element == nullptr || IsContextRoot(element))
            return nullptr;
        if (element->GetTagName() == "selectbox" && element->GetParentNode() != nullptr && SelectBox(element->GetParentNode()) == element)
            element = element->GetParentNode();
        return element;
    }

    Rml::Element* NormalizeTarget(Page& page, Rml::Element* element)
    {
        if (element == nullptr || IsContextRoot(element))
            return nullptr;
        while (element != nullptr && (IsPartOfControl(element) || IsText(element)))
            element = element->GetParentNode();
        if (element == nullptr || IsContextRoot(element))
            return nullptr;
        if (element->GetTagName() == "selectbox" && element->GetParentNode() != nullptr && SelectBox(element->GetParentNode()) == element)
            element = element->GetParentNode();
        return InDocument(page, element) ? element : nullptr;
    }

    // ---- The tree ----

    enum Relative { kParent, kFirst, kLast, kNext, kPrevious, kParentElement, kFirstElement, kLastElement, kNextElement, kPreviousElement };

    JSValue GetRelative(JSContext* context, JSValueConst thisValue, int which)
    {
        SELF();
        Page& page = *self.page;
        if (which == kParent || which == kParentElement)
        {
            if (self.node->fragment)
                return JS_NULL;
            if (self.element == page.document)
                return which == kParent ? JS_DupValue(context, page.documentObject) : JS_NULL;
            Rml::Element* parent = ParentOf(self.element);
            return which == kParentElement && (parent == nullptr || IsText(parent)) ? JS_NULL : Wrap(page, parent);
        }

        if (which == kFirst || which == kLast)
        {
            Rml::Element* container = Container(self.element);
            int count = container->GetNumChildren();
            return Wrap(page, count == 0 ? nullptr : container->GetChild(which == kFirst ? 0 : count - 1));
        }

        if (which == kFirstElement || which == kLastElement)
        {
            Rml::Element* container = Container(self.element);
            int count = container->GetNumChildren();
            int start = which == kFirstElement ? 0 : count - 1;
            int step = which == kFirstElement ? 1 : -1;
            for (int i = start; i >= 0 && i < count; i += step)
            {
                if (Expired(page))
                    return ThrowInterrupted(context);
                Rml::Element* child = container->GetChild(i);
                if (!IsText(child))
                    return Wrap(page, child);
            }

            return JS_NULL;
        }

        if (self.node->fragment || IsPartOfControl(self.element))
            return JS_NULL;
        Rml::Element* parent = self.element->GetParentNode();
        if (parent == nullptr || self.element == page.document)
            return JS_NULL;
        Rml::Element* sibling = (which == kNext || which == kNextElement) ? self.element->GetNextSibling() : self.element->GetPreviousSibling();
        if (which == kNextElement || which == kPreviousElement)
        {
            while (sibling != nullptr && !IsPartOfControl(sibling))
            {
                if (Expired(page))
                    return ThrowInterrupted(context);
                if (!IsText(sibling))
                    return Wrap(page, sibling);
                sibling = which == kNextElement ? sibling->GetNextSibling() : sibling->GetPreviousSibling();
            }

            return JS_NULL;
        }

        return Wrap(page, sibling != nullptr && IsPartOfControl(sibling) ? nullptr : sibling);
    }

    JSValue GetChildElementCount(JSContext* context, JSValueConst thisValue, int)
    {
        SELF();
        Rml::Element* container = Container(self.element);
        int32_t count = 0;
        for (int i = 0; i < container->GetNumChildren(); i++)
        {
            if (Expired(*self.page))
                return ThrowInterrupted(context);
            if (!IsText(container->GetChild(i)))
                count++;
        }

        return JS_NewInt32(context, count);
    }

    JSValue GetChildren(JSContext* context, JSValueConst thisValue, int elementsOnly)
    {
        SELF();
        JSValue array = JS_NewArray(context);
        Rml::Element* container = Container(self.element);
        uint32_t index = 0;
        for (int i = 0; i < container->GetNumChildren() && !JS_IsException(array); i++)
        {
            Rml::Element* child = container->GetChild(i);
            if (elementsOnly != 0 && IsText(child))
                continue;
            JSValue node = Wrap(*self.page, child);
            if (JS_IsException(node) || JS_SetPropertyUint32(context, array, index++, node) < 0)
            {
                JS_FreeValue(context, array);
                return JS_EXCEPTION;
            }
        }

        return array;
    }

    // Whether this element or any descendant has a live JavaScript wrapper.
    bool HasWrappedNode(Page& page, Rml::Element* element)
    {
        if (Found(page, element) != nullptr)
            return true;
        for (int i = 0; i < element->GetNumChildren(true); i++)
            if (HasWrappedNode(page, element->GetChild(i)))
                return true;
        return false;
    }

    // Moves direct children that scripts hold (or that contain nodes scripts hold) out into detached groups so that innerHTML/textContent/replaceChildren
    // leave them usable instead of destroying them. Returns false if `parent` itself died during detachment events.
    bool DetachHeldChildren(Page& page, NodeData* parentNode, Rml::Element* parent)
    {
        Rml::Element* container = Container(parent);
        if (page.nodes.empty() || container->GetNumChildren() == 0)
            return parentNode->element.get() == parent;
        std::vector<Rml::ObserverPtr<Rml::Element>> held;
        for (int i = 0; i < container->GetNumChildren(); i++)
        {
            if (Expired(page))
                return false;
            Rml::Element* child = container->GetChild(i);
            if (!IsPartOfControl(child) && HasWrappedNode(page, child))
                held.push_back(child->GetObserverPtr());
        }

        // Remove back-to-front so RmlUi does not shift remaining DOM children on every removal.
        for (size_t i = held.size(); i-- > 0;)
        {
            if (Expired(page))
                return false;
            const auto& obs = held[i];
            if (parentNode->element.get() != parent)
                return false;
            Rml::Element* child = obs.get();
            if (child == nullptr || child->GetParentNode() != container || IsPartOfControl(child))
                continue;
            Rml::ElementPtr taken = container->RemoveChild(child);
            if (!taken)
                continue;
            if (NodeData* childNode = Found(page, child))
            {
                childNode->owned = std::move(taken);
                Regroup(page, child);
                page.detached++;
            }
            else
            {
                // A script holds a descendant: wrap this root so it owns the detached subtree inside the descendant's group.
                JSValue wrapper = Adopt(page, std::move(taken));
                if (JS_IsException(wrapper))
                    ReportException(page);
                else
                    JS_FreeValue(page.context, wrapper);
            }
        }

        return parentNode->element.get() == parent;
    }

    // Removes all DOM children back-to-front while respecting the page time limit.
    bool ClearChildren(Page& page, NodeData* parentNode, Rml::Element* parent)
    {
        Rml::Element* container = Container(parent);
        while (container->GetNumChildren() > 0 && parentNode->element.get() == parent)
        {
            if (Expired(page))
                return false;
            if (!container->RemoveChild(container->GetChild(container->GetNumChildren() - 1)))
                break;
        }

        return parentNode->element.get() == parent;
    }

    // Puts `child` into `parent`, before `before` or last. Unpacks a DocumentFragment's children in order.
    JSValue Insert(JSContext* context, Self& self, JSValueConst childValue, JSValueConst beforeValue)
    {
        Page& page = *self.page;
        Self child(context, childValue);
        if (!child)
            return JS_EXCEPTION;
        Rml::Element* before = nullptr;
        Rml::ObserverPtr<Rml::Element> beforeObs;
        if (!JS_IsNull(beforeValue) && !JS_IsUndefined(beforeValue))
        {
            Self reference(context, beforeValue);
            if (!reference)
                return JS_EXCEPTION;
            before = reference.element;
            if (before->GetParentNode() != Container(self.element))
                return JS_ThrowTypeError(context, "the node to insert before is not a child of this one");
            beforeObs = before->GetObserverPtr();
        }

        Rml::Element* parent = self.element;
        Rml::Element* element = child.element;
        if (IsText(parent) || !CanChangeChildren(Container(parent)))
            return JS_ThrowTypeError(context, "this node takes no children");
        if (child.node->fragment)
        {
            if (child.node == self.node)
                return JS_ThrowTypeError(context, "a fragment cannot go into itself");
            if (element->GetNumChildren() == 0)
                return JS_DupValue(context, childValue);
            if (DepthOf(Container(parent)) + HeightOf(element) - 1 > kMaxTreeDepth)
                return JS_ThrowRangeError(context, "elements nest too deep");
            std::vector<Rml::ObserverPtr<Rml::Element>> items;
            for (int i = 0; i < element->GetNumChildren(); i++)
                items.push_back(element->GetChild(i)->GetObserverPtr());
            for (const auto& obs : items)
            {
                if (Expired(page))
                    return ThrowInterrupted(context);
                if (self.node->element.get() != parent)
                    return JS_ThrowTypeError(context, "the element is gone");
                Rml::Element* item = obs.get();
                if (item == nullptr || item->GetParentNode() != element)
                    continue;
                Rml::ElementPtr taken = element->RemoveChild(item);
                if (!taken)
                    continue;
                if (self.node->element.get() != parent)
                {
                    if (child.node->element.get() == element)
                        element->AppendChild(std::move(taken));
                    else
                        page.graveyard.push_back(std::move(taken));
                    return JS_ThrowTypeError(context, "the element is gone");
                }

                const bool loops = taken->Contains(parent);
                if (loops || DepthOf(Container(parent)) + HeightOf(taken.get()) > kMaxTreeDepth)
                {
                    element->AppendChild(std::move(taken));
                    return loops ? JS_ThrowTypeError(context, "a node cannot go into itself") : JS_ThrowRangeError(context, "elements nest too deep");
                }

                Rml::Element* container = Container(parent);
                Rml::Element* anchor = beforeObs.get();
                if (anchor != nullptr && anchor->GetParentNode() == container)
                    container->InsertBefore(std::move(taken), anchor);
                else
                    container->AppendChild(std::move(taken));
                if (Rml::Element* liveItem = obs.get())
                    Regroup(page, liveItem);
            }

            return JS_DupValue(context, childValue);
        }

        if (rmlui_dynamic_cast<Rml::ElementDocument*>(element) != nullptr || element->Contains(parent))
            return JS_ThrowTypeError(context, "a node cannot go into itself");
        if (IsPartOfControl(element))
            return JS_ThrowTypeError(context, "the element is part of a control");
        if (DepthOf(Container(parent)) + HeightOf(element) > kMaxTreeDepth)
            return JS_ThrowRangeError(context, "elements nest too deep");
        if (element == before)
            return JS_DupValue(context, childValue);

        Rml::ElementPtr taken;
        if (Rml::Element* old = element->GetParentNode())
        {
            taken = old->RemoveChild(element);
            page.touched++;
        }
        else
            taken = std::move(child.node->owned);
        if (!taken)
            return JS_ThrowTypeError(context, "another script holds the element");

        // Taking it out sends events, whose handlers may have changed anything.
        if (self.node->element.get() != parent)
        {
            child.node->owned = std::move(taken);
            Regroup(page, element);
            return JS_ThrowTypeError(context, "the element is gone");
        }

        // ... and may have moved the parent into it, or deeper: a tree that contains itself has no end to walk.
        const bool loops = element->Contains(parent);
        if (loops || DepthOf(Container(parent)) + HeightOf(element) > kMaxTreeDepth)
        {
            child.node->owned = std::move(taken);
            Regroup(page, element);
            return loops ? JS_ThrowTypeError(context, "a node cannot go into itself") : JS_ThrowRangeError(context, "elements nest too deep");
        }

        Rml::Element* container = Container(parent);
        Rml::Element* anchor = beforeObs.get();
        if (anchor != nullptr && anchor->GetParentNode() == container)
            container->InsertBefore(std::move(taken), anchor);
        else
            container->AppendChild(std::move(taken));
        Regroup(page, element);
        return JS_DupValue(context, childValue);
    }

    JSValue RemoveFrom(JSContext* context, Page& page, Rml::Element* parent, Self& child)
    {
        Rml::Element* element = child.element;
        if (parent == nullptr || element->GetParentNode() != parent)
            return JS_ThrowTypeError(context, "the node is not a child of this one");
        if (element == page.document || IsPartOfControl(element) || !CanChangeChildren(parent))
            return JS_ThrowTypeError(context, "the element cannot be removed");
        Rml::ElementPtr taken = parent->RemoveChild(element);
        if (!taken)
            return JS_UNDEFINED;
        child.node->owned = std::move(taken);
        Regroup(page, element);
        page.detached++;
        return JS_UNDEFINED;
    }

    JSValue AppendChild(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        return Insert(context, self, ARGUMENT(0), JS_NULL);
    }

    JSValue InsertBefore(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        return Insert(context, self, ARGUMENT(0), ARGUMENT(1));
    }

    JSValue RemoveChild(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        Self child(context, ARGUMENT(0));
        if (!child)
            return JS_EXCEPTION;
        JSValue result = RemoveFrom(context, *self.page, Container(self.element), child);
        return JS_IsException(result) ? result : JS_DupValue(context, argv[0]);
    }

    JSValue ReplaceChild(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        Self old(context, ARGUMENT(1));
        if (!old)
            return JS_EXCEPTION;
        if (old.element->GetParentNode() != Container(self.element))
            return JS_ThrowTypeError(context, "the node is not a child of this one");
        if (JS_GetOpaque(ARGUMENT(0), g_nodeClass) == old.node)
            return JS_DupValue(context, argv[1]);
        JSValue inserted = Insert(context, self, ARGUMENT(0), argv[1]);
        if (JS_IsException(inserted))
            return inserted;
        JS_FreeValue(context, inserted);
        if (self.node->element.get() == self.element && old.node->element.get() == old.element && old.element->GetParentNode() == Container(self.element))
        {
            JSValue result = RemoveFrom(context, *self.page, Container(self.element), old);
            if (JS_IsException(result))
                return result;
        }

        return JS_DupValue(context, argv[1]);
    }

    JSValue Remove(JSContext* context, JSValueConst thisValue, int, JSValueConst*)
    {
        SELF();
        if (self.node->fragment)
            return JS_UNDEFINED;
        Rml::Element* parent = self.element->GetParentNode();
        if (parent == nullptr)
            return JS_UNDEFINED;
        return RemoveFrom(context, *self.page, parent, self);
    }

    // Converts append/prepend/before/after/replaceWith/replaceChildren arguments into a list of node JSValues (owned by the caller).
    bool ConvertNodes(JSContext* context, Page& page, int argc, JSValueConst* argv, std::vector<JSValue>& out)
    {
        if (argc > kMaxVarArgs)
        {
            JS_ThrowRangeError(context, "too many nodes (%d)", kMaxVarArgs);
            return false;
        }

        for (int i = 0; i < argc; i++)
        {
            if (Expired(page))
            {
                ThrowInterrupted(context);
                for (JSValue v : out)
                    JS_FreeValue(context, v);
                out.clear();
                return false;
            }

            if (JS_GetOpaque(argv[i], g_nodeClass) != nullptr)
            {
                Self nodeCheck(context, argv[i]);
                if (!nodeCheck)
                {
                    for (JSValue v : out)
                        JS_FreeValue(context, v);
                    out.clear();
                    return false;
                }

                out.push_back(JS_DupValue(context, argv[i]));
            }
            else
            {
                std::string text;
                if (!StringOf(context, argv[i], text) || !Charge(page, 1 + ByteUnits(text.size())))
                {
                    for (JSValue v : out)
                        JS_FreeValue(context, v);
                    out.clear();
                    return false;
                }

                Rml::ElementPtr made = page.document->CreateTextNode("");
                if (auto* t = rmlui_dynamic_cast<Rml::ElementText*>(made.get()))
                    t->SetText(text);
                JSValue node = Adopt(page, std::move(made));
                if (JS_IsException(node))
                {
                    for (JSValue v : out)
                        JS_FreeValue(context, v);
                    out.clear();
                    return false;
                }

                out.push_back(node);
            }
        }

        return true;
    }

    std::vector<Rml::Element*> ElementsInList(const std::vector<JSValue>& nodes)
    {
        std::vector<Rml::Element*> elements;
        elements.reserve(nodes.size());
        for (JSValue v : nodes)
            if (auto* n = static_cast<NodeData*>(JS_GetOpaque(v, g_nodeClass)); n != nullptr)
                if (Rml::Element* el = n->element.get())
                    elements.push_back(el);
        std::sort(elements.begin(), elements.end());
        return elements;
    }

    void FreeValues(JSContext* context, std::vector<JSValue>& values)
    {
        for (JSValue v : values)
            JS_FreeValue(context, v);
        values.clear();
    }

    JSValue InsertList(JSContext* context, Self& parent, const std::vector<JSValue>& nodes, Rml::Element* before)
    {
        Page& page = *parent.page;
        Rml::ObserverPtr<Rml::Element> beforeObs = before != nullptr ? before->GetObserverPtr() : Rml::ObserverPtr<Rml::Element>{};
        for (JSValue node : nodes)
        {
            if (Expired(page))
                return ThrowInterrupted(context);
            if (parent.node->element.get() != parent.element)
                return JS_ThrowTypeError(context, "the element is gone");
            Rml::Element* anchor = beforeObs.get();
            JSValue anchorVal = (anchor != nullptr && anchor->GetParentNode() == Container(parent.element)) ? Wrap(page, anchor) : JS_NULL;
            if (JS_IsException(anchorVal))
                return JS_EXCEPTION;
            JSValue result = Insert(context, parent, node, anchorVal);
            JS_FreeValue(context, anchorVal);
            if (JS_IsException(result))
                return result;
            JS_FreeValue(context, result);
        }

        return JS_UNDEFINED;
    }

    JSValue AppendNodes(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        if (IsText(self.element) || !CanChangeChildren(Container(self.element)))
            return JS_ThrowTypeError(context, "this node takes no children");
        std::vector<JSValue> nodes;
        if (!ConvertNodes(context, *self.page, argc, argv, nodes))
            return JS_EXCEPTION;
        JSValue result = InsertList(context, self, nodes, nullptr);
        FreeValues(context, nodes);
        return result;
    }

    JSValue PrependNodes(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        if (IsText(self.element) || !CanChangeChildren(Container(self.element)))
            return JS_ThrowTypeError(context, "this node takes no children");
        std::vector<JSValue> nodes;
        if (!ConvertNodes(context, *self.page, argc, argv, nodes))
            return JS_EXCEPTION;
        if (self.node->element.get() != self.element)
        {
            FreeValues(context, nodes);
            return JS_ThrowTypeError(context, "the element is gone");
        }

        Page& page = *self.page;
        std::vector<Rml::Element*> nodeElements = ElementsInList(nodes);
        Rml::Element* container = Container(self.element);
        Rml::Element* anchor = nullptr;
        for (int i = 0; i < container->GetNumChildren(); i++)
        {
            if (Expired(page))
            {
                FreeValues(context, nodes);
                return ThrowInterrupted(context);
            }

            Rml::Element* candidate = container->GetChild(i);
            if (!std::binary_search(nodeElements.begin(), nodeElements.end(), candidate))
            {
                anchor = candidate;
                break;
            }
        }

        JSValue result = InsertList(context, self, nodes, anchor);
        FreeValues(context, nodes);
        return result;
    }

    JSValue ReplaceChildren(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        Page& page = *self.page;
        if (IsText(self.element) || !CanChangeChildren(Container(self.element)))
            return JS_ThrowTypeError(context, "this node takes no children");
        std::vector<JSValue> nodes;
        if (!ConvertNodes(context, page, argc, argv, nodes))
            return JS_EXCEPTION;
        if (!DetachHeldChildren(page, self.node, self.element))
        {
            FreeValues(context, nodes);
            return Expired(page) ? ThrowInterrupted(context) : JS_ThrowTypeError(context, "the element is gone");
        }

        if (!ClearChildren(page, self.node, self.element))
        {
            FreeValues(context, nodes);
            return Expired(page) ? ThrowInterrupted(context) : JS_ThrowTypeError(context, "the element is gone");
        }

        JSValue result = InsertList(context, self, nodes, nullptr);
        FreeValues(context, nodes);
        return result;
    }

    enum SiblingEdit { kBefore, kAfter, kReplaceWith };

    JSValue EditAtSelf(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv, int which)
    {
        SELF();
        Page& page = *self.page;
        if (self.node->fragment || self.element == page.document)
            return JS_UNDEFINED;
        Rml::Element* parentEl = ParentOf(self.element);
        if (parentEl == nullptr)
            return JS_UNDEFINED;
        std::vector<JSValue> nodes;
        if (!ConvertNodes(context, page, argc, argv, nodes))
            return JS_EXCEPTION;
        if (self.node->element.get() != self.element)
        {
            FreeValues(context, nodes);
            return JS_ThrowTypeError(context, "the element is gone");
        }

        parentEl = ParentOf(self.element);
        if (parentEl == nullptr)
        {
            FreeValues(context, nodes);
            return JS_UNDEFINED;
        }

        std::vector<Rml::Element*> nodeElements = ElementsInList(nodes);
        Rml::Element* container = Container(parentEl);
        Rml::Element* anchor = nullptr;
        if (which == kBefore)
        {
            // Viable previous sibling: insert right after it (before its next sibling, or before first child if none).
            Rml::Element* prev = self.element->GetPreviousSibling();
            while (prev != nullptr && std::binary_search(nodeElements.begin(), nodeElements.end(), prev))
            {
                if (Expired(page))
                {
                    FreeValues(context, nodes);
                    return ThrowInterrupted(context);
                }

                prev = prev->GetPreviousSibling();
            }

            anchor = prev != nullptr ? prev->GetNextSibling() : (container->GetNumChildren() > 0 ? container->GetChild(0) : nullptr);
            while (anchor != nullptr && std::binary_search(nodeElements.begin(), nodeElements.end(), anchor))
            {
                if (Expired(page))
                {
                    FreeValues(context, nodes);
                    return ThrowInterrupted(context);
                }

                anchor = anchor->GetNextSibling();
            }
        }
        else
        {
            // Viable next sibling.
            anchor = self.element->GetNextSibling();
            while (anchor != nullptr && std::binary_search(nodeElements.begin(), nodeElements.end(), anchor))
            {
                if (Expired(page))
                {
                    FreeValues(context, nodes);
                    return ThrowInterrupted(context);
                }

                anchor = anchor->GetNextSibling();
            }
        }

        JSValue parentVal = Wrap(page, parentEl);
        if (JS_IsException(parentVal))
        {
            FreeValues(context, nodes);
            return JS_EXCEPTION;
        }

        Self parent(context, parentVal);
        if (!parent)
        {
            JS_FreeValue(context, parentVal);
            FreeValues(context, nodes);
            return JS_EXCEPTION;
        }

        Rml::ObserverPtr<Rml::Element> anchorObs = anchor != nullptr ? anchor->GetObserverPtr() : Rml::ObserverPtr<Rml::Element>{};
        if (which == kReplaceWith && !std::binary_search(nodeElements.begin(), nodeElements.end(), self.element) && self.element->GetParentNode() == container)
        {
            JSValue removed = RemoveFrom(context, page, container, self);
            if (JS_IsException(removed))
            {
                JS_FreeValue(context, parentVal);
                FreeValues(context, nodes);
                return removed;
            }
        }

        JSValue result = InsertList(context, parent, nodes, anchorObs.get());
        JS_FreeValue(context, parentVal);
        FreeValues(context, nodes);
        return result;
    }

    bool IsContextAlive(const Rml::Context* context)
    {
        if (context == nullptr)
            return false;
        for (int i = 0; i < Rml::GetNumContexts(); i++)
            if (Rml::GetContext(i) == context)
                return true;
        return false;
    }

    // Clones a node (element, text, comment, or DocumentFragment) without listeners or JS expando properties,
    // keeping source writers combined with `caller` so cloning never grants higher rights.
    JSValue CloneNodeInternal(JSContext* context, Page& page, NodeData* srcNode, Rml::Element* src, bool deep, size_t depth, uint32_t caller)
    {
        if (depth > kMaxTreeDepth)
            return JS_ThrowRangeError(context, "elements nest too deep");
        if (Expired(page))
            return ThrowInterrupted(context);
        uint32_t srcCode = src->writers.code;
        uint32_t srcFiles = src->writers.files;
        uint32_t outCode = BothWriters(srcCode, caller);
        uint32_t outFiles = BothWriters(srcFiles, caller);
        if (srcNode != nullptr && srcNode->comment)
        {
            if (!Charge(page, 1 + ByteUnits(srcNode->data.size())))
                return JS_EXCEPTION;
            WriterScope scope(BothWriters(outCode, outFiles));
            Rml::ElementPtr made = page.document->CreateTextNode("");
            if (made)
            {
                made->writers.code = outCode;
                made->writers.files = outFiles;
            }
            JSValue copy = Adopt(page, std::move(made), false, true);
            if (!JS_IsException(copy))
            {
                auto* copyNode = static_cast<NodeData*>(JS_GetOpaque(copy, g_nodeClass));
                copyNode->comment = true;
                copyNode->data = srcNode->data;
            }

            return copy;
        }

        if (auto* text = rmlui_dynamic_cast<Rml::ElementText*>(src))
        {
            const Rml::String& content = text->GetText();
            if (!Charge(page, 1 + ByteUnits(content.size())))
                return JS_EXCEPTION;
            WriterScope scope(BothWriters(outCode, outFiles));
            Rml::ElementPtr made = page.document->CreateTextNode("");
            if (auto* t = rmlui_dynamic_cast<Rml::ElementText*>(made.get()))
                t->SetText(content);
            if (made)
            {
                made->writers.code = outCode;
                made->writers.files = outFiles;
            }
            return Adopt(page, std::move(made));
        }

        bool isFragment = srcNode != nullptr && srcNode->fragment;
        if (!isFragment && rmlui_dynamic_cast<Rml::ElementDocument*>(src) != nullptr)
            return JS_ThrowTypeError(context, "the document cannot be cloned");
        if (!Charge(page, 1))
            return JS_EXCEPTION;
        Rml::ElementPtr made;
        {
            WriterScope scope(BothWriters(outCode, outFiles));
            made = page.document->CreateElement(isFragment ? "div" : src->GetTagName());
            if (!made)
                return JS_ThrowInternalError(context, "no element could be made");
            Rml::Element* dst = made.get();
            dst->writers.code = outCode;
            dst->writers.files = outFiles;
            if (!isFragment)
            {
                for (const auto& [name, value] : src->GetAttributes())
                {
                    if (name == "style")
                        continue;
                    Rml::String str = value.Get<Rml::String>();
                    if (!Charge(page, std::max<size_t>(1, ByteUnits(name.size() + str.size()))))
                        return JS_EXCEPTION;
                    if (name == "id")
                        dst->SetId(str);
                    else if (name == "class")
                        dst->SetClassNames(str);
                    else
                        dst->SetAttribute(name, str);
                }

                for (const auto& [id, prop] : src->GetLocalStyleProperties())
                {
                    size_t cost = 1 + (prop.value.GetType() == Rml::Variant::STRING ? ByteUnits(prop.value.Get<Rml::String>().size()) : 0);
                    if (!Charge(page, cost))
                        return JS_EXCEPTION;
                    dst->SetProperty(id, prop);
                }

                if (rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(src) == nullptr)
                    if (auto* srcControl = rmlui_dynamic_cast<Rml::ElementFormControl*>(src))
                        if (auto* dstControl = rmlui_dynamic_cast<Rml::ElementFormControl*>(dst))
                        {
                            Rml::String val = srcControl->GetValue();
                            if (!Charge(page, ByteUnits(val.size())))
                                return JS_EXCEPTION;
                            dstControl->SetValue(val);
                        }
            }
        }

        Rml::Element* dst = made.get();
        JSValue copy = Adopt(page, std::move(made), isFragment);
        if (JS_IsException(copy) || !deep)
            return copy;
        Rml::Element* srcContainer = Container(src);
        Rml::Element* dstContainer = Container(dst);
        for (int i = 0; i < srcContainer->GetNumChildren(); i++)
        {
            Rml::Element* child = srcContainer->GetChild(i);
            if (IsPartOfControl(child))
                continue;
            JSValue childCopy = CloneNodeInternal(context, page, Found(page, child), child, true, depth + 1, caller);
            if (JS_IsException(childCopy))
            {
                JS_FreeValue(context, copy);
                return JS_EXCEPTION;
            }

            auto* childNode = static_cast<NodeData*>(JS_GetOpaque(childCopy, g_nodeClass));
            Rml::Element* childEl = childNode->element.get();
            if (childNode->owned)
            {
                dstContainer->AppendChild(std::move(childNode->owned));
                Regroup(page, childEl);
            }

            JS_FreeValue(context, childCopy);
        }

        if (auto* srcSelect = rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(src))
            if (auto* dstSelect = rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(dst))
            {
                WriterScope scope(BothWriters(outCode, outFiles));
                dstSelect->SetValue(srcSelect->GetValue());
            }

        return copy;
    }

    JSValue CloneNode(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        int deep = argc > 0 ? JS_ToBool(context, argv[0]) : 0;
        if (deep < 0)
            return JS_EXCEPTION;
        STILL();
        return CloneNodeInternal(context, *self.page, self.node, self.element, deep > 0, 1, CurrentWriter());
    }

    JSValue MatchesSelector(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        if (self.node->fragment)
            return JS_ThrowTypeError(context, "not an element");
        std::string selector;
        if (!StringOf(context, ARGUMENT(0), selector, kMaxSelector))
            return JS_EXCEPTION;
        STILL();
        return JS_NewBool(context, self.element->Matches(selector));
    }

    JSValue ClosestSelector(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        if (self.node->fragment)
            return JS_ThrowTypeError(context, "not an element");
        std::string selector;
        if (!StringOf(context, ARGUMENT(0), selector, kMaxSelector))
            return JS_EXCEPTION;
        STILL();
        for (Rml::Element* e = self.element; e != nullptr && !IsContextRoot(e); e = ParentOf(e))
            if (e->Matches(selector))
                return Wrap(*self.page, e);
        return JS_NULL;
    }

    JSValue Contains(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        if (JS_IsNull(ARGUMENT(0)) || JS_IsUndefined(ARGUMENT(0)) || (JS_VALUE_GET_TAG(argv[0]) == JS_VALUE_GET_TAG(self.page->documentObject) && JS_VALUE_GET_PTR(argv[0]) == JS_VALUE_GET_PTR(self.page->documentObject)))
            return JS_FALSE;
        Self other(context, argv[0]);
        if (!other)
            return JS_EXCEPTION;
        return JS_NewBool(context, self.element->Contains(other.element));
    }

    // ---- Text ----

    enum NodeProperty { kNodeType, kNodeName, kNodeValue, kData, kTextContent, kIsConnected, kOwnerDocument };

    void AppendText(Rml::Element* element, std::string& into) { weft::AppendText(element, into, kMaxText); }

    std::string Upper(std::string text)
    {
        for (char& c : text)
            if (c >= 'a' && c <= 'z')
                c = (char)(c - 'a' + 'A');
        return text;
    }

    JSValue GetNode(JSContext* context, JSValueConst thisValue, int which)
    {
        SELF();
        auto* text = rmlui_dynamic_cast<Rml::ElementText*>(self.element);
        switch (which)
        {
        case kNodeType: return JS_NewInt32(context, self.node->fragment ? 11 : self.node->comment ? 8 : text != nullptr ? 3 : 1);
        case kNodeName:
            return String(context, self.node->fragment ? "#document-fragment" : self.node->comment ? "#comment" : text != nullptr ? "#text" : Upper(self.element->GetTagName()));
        case kNodeValue:
        case kData:
            if (self.node->fragment)
                return which == kData ? JS_UNDEFINED : JS_NULL;
            if (self.node->comment)
                return String(context, self.node->data);
            if (text != nullptr)
                return String(context, text->GetText());
            return which == kData ? JS_UNDEFINED : JS_NULL;
        case kTextContent:
        {
            if (self.node->comment)
                return String(context, self.node->data);
            std::string all;
            AppendText(self.element, all);
            return String(context, all);
        }
        case kIsConnected:
        {
            if (self.node->fragment)
                return JS_FALSE;
            Rml::Element* top = self.element;
            while (top != self.page->document && top->GetParentNode() != nullptr)
                top = top->GetParentNode();
            return JS_NewBool(context, top == self.page->document && self.page->document->GetParentNode() != nullptr);
        }
        default: return JS_DupValue(context, self.page->documentObject);
        }
    }

    JSValue SetNode(JSContext* context, JSValueConst thisValue, JSValueConst value, int which)
    {
        SELF();
        std::string text;
        if (!JS_IsNull(value) && !JS_IsUndefined(value) && !StringOf(context, value, text))
            return JS_EXCEPTION;
        STILL();
        Page& page = *self.page;
        auto* node = rmlui_dynamic_cast<Rml::ElementText*>(self.element);
        if (self.node->comment)
        {
            if (!Charge(page, ByteUnits(text.size())))
                return JS_EXCEPTION;
            STILL();
            self.node->data = std::move(text);
        }
        else if (node != nullptr)
        {
            if (!Charge(page, ByteUnits(text.size())))
                return JS_EXCEPTION;
            STILL();
            node->SetText(text);
        }
        else if (which == kTextContent)
        {
            Rml::Element* element = self.element;
            if (!CanChangeChildren(element))
                return JS_ThrowTypeError(context, "this element keeps its children");
            if (!Charge(page, 1 + ByteUnits(text.size())))
                return JS_EXCEPTION;
            STILL();
            if (!DetachHeldChildren(page, self.node, element))
                return Expired(page) ? ThrowInterrupted(context) : JS_ThrowTypeError(context, "the element is gone");
            if (!ClearChildren(page, self.node, element))
                return Expired(page) ? ThrowInterrupted(context) : JS_ThrowTypeError(context, "the element is gone");
            element->SetInnerRML("");
            page.touched++;
            STILL();
            if (!text.empty())
            {
                Rml::ElementPtr made = page.document->CreateTextNode("");
                if (auto* added = rmlui_dynamic_cast<Rml::ElementText*>(made.get()))
                {
                    added->SetText(text);
                    Container(element)->AppendChild(std::move(made));
                }
            }
        }

        return JS_UNDEFINED;
    }

    // ---- Elements ----

    bool IsCheckableInput(const Rml::Element* element, bool& isRadio)
    {
        if (rmlui_dynamic_cast<const Rml::ElementFormControlInput*>(element) == nullptr)
            return false;
        std::string type = Lower(element->GetAttribute<Rml::String>("type", "text"));
        if (type == "checkbox")
        {
            isRadio = false;
            return true;
        }

        if (type == "radio")
        {
            isRadio = true;
            return true;
        }

        return false;
    }

    Rml::Element* FindCheckedRadio(Page& page, Rml::Element* radio)
    {
        std::string name = radio->GetAttribute<Rml::String>("name", "");
        Rml::Element* scope = radio->GetParentNode();
        bool inForm = false;
        while (scope != nullptr)
        {
            if (scope->GetTagName() == "form")
            {
                inForm = true;
                break;
            }

            scope = scope->GetParentNode();
        }

        if (scope == nullptr)
            scope = page.document;
        if (scope == nullptr)
            return nullptr;

        std::vector<Rml::Element*> stack = { scope };
        while (!stack.empty())
        {
            Rml::Element* cur = stack.back();
            stack.pop_back();
            if (cur != radio && rmlui_dynamic_cast<Rml::ElementFormControlInput*>(cur) != nullptr
                && cur->GetAttribute<Rml::String>("type", "text") == "radio"
                && cur->GetAttribute<Rml::String>("name", "") == name
                && cur->HasAttribute("checked"))
                return cur;
            for (int i = cur->GetNumChildren(); i-- > 0;)
            {
                Rml::Element* child = cur->GetChild(i);
                if (!inForm && child->GetTagName() == "form")
                    continue;
                stack.push_back(child);
            }
        }

        return nullptr;
    }

    PendingClick* PendingClickOf(uint64_t serial)
    {
        if (serial == 0)
            return nullptr;
        for (auto it = g_clickToggles.rbegin(); it != g_clickToggles.rend(); ++it)
            if (it->serial == serial)
                return &(*it);
        return nullptr;
    }

    void MarkClickCheckedWritten(Page& page, Rml::Element* element)
    {
        for (auto it = g_clickToggles.rbegin(); it != g_clickToggles.rend(); ++it)
            if (it->page == &page && (it->target.get() == element || (it->isRadio && it->prevRadio.get() == element)))
                it->wroteChecked = true;
    }

    bool EffectiveChecked(Page& page, Rml::Element* element)
    {
        for (auto it = g_clickToggles.rbegin(); it != g_clickToggles.rend(); ++it)
        {
            if (it->page != &page || it->wroteChecked || it->finished)
                continue;
            if (it->target.get() == element)
                return it->newChecked;
            if (it->isRadio && it->prevRadio.get() == element)
                return false;
        }

        return element->HasAttribute("checked");
    }

    enum ElementProperty { kTagName, kLocalName, kId, kClassName, kType, kValue, kChecked, kDisabled, kSelected, kSelectedIndex, kOptions, kInnerHtml, kNamespace, kAttributes };

    JSValue GetElement(JSContext* context, JSValueConst thisValue, int which)
    {
        SELF();
        Rml::Element* element = self.element;
        switch (which)
        {
        case kTagName: return String(context, Upper(element->GetTagName()));
        case kLocalName: return String(context, element->GetTagName());
        case kId: return String(context, element->GetId());
        case kClassName: return String(context, element->GetClassNames());
        case kType:
            if (rmlui_dynamic_cast<Rml::ElementFormControlInput*>(element) != nullptr)
            {
                std::string type = Lower(element->GetAttribute<Rml::String>("type", "text"));
                return String(context, type.empty() ? "text" : type);
            }
            if (rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(element) != nullptr)
                return JS_NewString(context, "select-one");
            if (rmlui_dynamic_cast<Rml::ElementFormControlTextArea*>(element) != nullptr)
                return JS_NewString(context, "textarea");
            if (element->GetTagName() == "button")
            {
                std::string type = Lower(element->GetAttribute<Rml::String>("type", "submit"));
                return String(context, type.empty() ? "submit" : type);
            }
            return JS_UNDEFINED;
        case kValue:
            if (auto* control = rmlui_dynamic_cast<Rml::ElementFormControl*>(element))
                return String(context, control->GetValue());
            if (element->GetTagName() == "option" && !element->HasAttribute("value"))
            {
                std::string text;
                AppendText(element, text);
                return String(context, text);
            }
            return String(context, element->GetAttribute<Rml::String>("value", ""));
        case kChecked: return JS_NewBool(context, EffectiveChecked(*self.page, element));
        case kDisabled: return JS_NewBool(context, element->HasAttribute("disabled"));
        case kSelected:
            if (element->GetTagName() != "option")
                return JS_UNDEFINED;
            if (Rml::Element* parent = ParentOf(element))
                if (auto* select = rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(parent))
                {
                    int sel = select->GetSelection();
                    return JS_NewBool(context, sel >= 0 && select->GetOption(sel) == element);
                }
            return JS_NewBool(context, element->HasAttribute("selected"));
        case kSelectedIndex:
            if (auto* select = rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(element))
                return JS_NewInt32(context, select->GetSelection());
            return JS_UNDEFINED;
        case kOptions:
        {
            auto* select = rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(element);
            if (select == nullptr)
                return JS_UNDEFINED;
            JSValue array = JS_NewArray(context);
            if (JS_IsException(array))
                return array;
            int count = select->GetNumOptions();
            for (int i = 0; i < count; i++)
            {
                if (Expired(*self.page))
                {
                    JS_FreeValue(context, array);
                    return ThrowInterrupted(context);
                }

                JSValue option = Wrap(*self.page, select->GetOption(i));
                if (JS_IsException(option) || JS_SetPropertyUint32(context, array, (uint32_t)i, option) < 0)
                {
                    JS_FreeValue(context, array);
                    return JS_EXCEPTION;
                }
            }

            return array;
        }
        case kInnerHtml: return String(context, element->GetInnerRML());
        case kNamespace: return JS_NewString(context, "http://www.w3.org/1999/xhtml");
        default:
        {
            std::vector<std::pair<std::string, std::string>> attributes;
            for (const auto& [name, value] : element->GetAttributes())
                attributes.emplace_back(name, value.Get<Rml::String>());
            JSValue array = JS_NewArray(context);
            if (JS_IsException(array))
                return array;
            for (size_t i = 0; i < attributes.size(); i++)
            {
                JSValue entry = JS_NewObject(context);
                if (JS_IsException(entry))
                {
                    JS_FreeValue(context, array);
                    return JS_EXCEPTION;
                }
                JSValue k = String(context, attributes[i].first);
                if (JS_IsException(k) || JS_SetPropertyStr(context, entry, "name", k) < 0)
                {
                    if (JS_IsException(k))
                        JS_FreeValue(context, entry);
                    JS_FreeValue(context, array);
                    return JS_EXCEPTION;
                }
                JSValue v = String(context, attributes[i].second);
                if (JS_IsException(v) || JS_SetPropertyStr(context, entry, "value", v) < 0)
                {
                    if (JS_IsException(v))
                        JS_FreeValue(context, entry);
                    JS_FreeValue(context, array);
                    return JS_EXCEPTION;
                }
                if (JS_SetPropertyUint32(context, array, (uint32_t)i, entry) < 0)
                {
                    // JS_SetPropertyUint32 consumes `entry` even on failure.
                    JS_FreeValue(context, array);
                    return JS_EXCEPTION;
                }
            }

            return array;
        }
        }
    }

    // Suppresses JS input/change events on specific elements during a programmatic setter while letting RmlUi's event reach data bindings and Luau.
    struct SuppressChange
    {
        Page& page;
        int count = 0;

        SuppressChange(Page& p, Rml::Element* a, Rml::Element* b = nullptr) : page(p)
        {
            if (a != nullptr) { page.suppressedChanges.push_back(a); count++; }
            if (b != nullptr && b != a) { page.suppressedChanges.push_back(b); count++; }
        }

        ~SuppressChange()
        {
            while (count-- > 0 && !page.suppressedChanges.empty())
                page.suppressedChanges.pop_back();
        }

        SuppressChange(const SuppressChange&) = delete;
        SuppressChange& operator=(const SuppressChange&) = delete;
    };

    bool IsRangeInput(const Rml::Element* element)
    {
        if (rmlui_dynamic_cast<const Rml::ElementFormControlInput*>(element) == nullptr)
            return false;
        std::string type = element->GetAttribute<Rml::String>("type", "text");
        for (char& c : type)
            if (c >= 'A' && c <= 'Z')
                c = (char)(c - 'A' + 'a');
        return type == "range";
    }

    void PushUserInput(const Rml::Event& event, Rml::Element* control)
    {
        if (control == nullptr)
            return;
        if (auto* numbered = dynamic_cast<const NumberedEvent*>(&event))
            g_userInputs.push_back({ numbered->serial, control->GetObserverPtr() });
    }

    bool IsUserChange(Page& page, const Rml::Event& event)
    {
        Rml::Element* target = NormalizeTarget(page, event.GetTargetElement());
        if (target == nullptr)
            return false;
        if (page.heldRange.get() == target)
            return true;
        for (const ActiveUserInput& in : g_userInputs)
            if (in.control.get() == target)
                return true;
        return false;
    }

    bool IsChangeSuppressed(Page& page, const Rml::Event& event)
    {
        if (page.suppressedChanges.empty())
            return false;
        Rml::Element* raw = event.GetTargetElement();
        Rml::Element* norm = NormalizeTarget(page, raw);
        for (Rml::Element* el : page.suppressedChanges)
            if (el == raw || el == norm)
                return true;
        return false;
    }

    JSValue SetElement(JSContext* context, JSValueConst thisValue, JSValueConst value, int which)
    {
        SELF();
        Page& page = *self.page;
        if (which == kChecked || which == kDisabled)
        {
            int b = JS_ToBool(context, value);
            if (b < 0)
                return JS_EXCEPTION;
            STILL();
            const char* name = which == kChecked ? "checked" : "disabled";
            bool on = b > 0;
            bool isRadio = false;
            if (which == kChecked)
            {
                MarkClickCheckedWritten(page, self.element);
                IsCheckableInput(self.element, isRadio);
            }

            if (on != self.element->HasAttribute(name))
            {
                std::optional<SuppressChange> suppress;
                if (which == kChecked)
                    suppress.emplace(page, self.element, isRadio && on ? FindCheckedRadio(page, self.element) : nullptr);
                if (on)
                    self.element->SetAttribute(name, Rml::String());
                else
                    self.element->RemoveAttribute(name);
            }

            return JS_UNDEFINED;
        }

        if (which == kSelected)
        {
            int b = JS_ToBool(context, value);
            if (b < 0)
                return JS_EXCEPTION;
            STILL();
            if (self.element->GetTagName() != "option")
                return JS_UNDEFINED;
            bool on = b > 0;
            Rml::Element* parent = ParentOf(self.element);
            auto* select = parent != nullptr ? rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(parent) : nullptr;
            SuppressChange suppress(page, self.element, select);
            if (on)
                self.element->SetAttribute("selected", Rml::String());
            else
                self.element->RemoveAttribute("selected");
            if (select != nullptr)
            {
                int count = select->GetNumOptions();
                for (int i = 0; i < count; i++)
                {
                    if (select->GetOption(i) != self.element)
                        continue;
                    if (on)
                    {
                        int prev = select->GetSelection();
                        if (prev >= 0 && prev != i)
                            if (Rml::Element* prevOpt = select->GetOption(prev))
                                prevOpt->RemoveAttribute("selected");
                        select->SetSelection(i);
                    }
                    break;
                }
            }

            return JS_UNDEFINED;
        }

        if (which == kSelectedIndex)
        {
            int32_t index = -1;
            if (JS_ToInt32(context, &index, value) < 0)
                return JS_EXCEPTION;
            STILL();
            if (auto* select = rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(self.element))
            {
                int count = select->GetNumOptions();
                if (index >= 0 && index < count)
                {
                    SuppressChange suppress(page, self.element);
                    select->SetSelection(index);
                }
            }

            return JS_UNDEFINED;
        }

        std::string text;
        if (!(JS_IsNull(value) && (which == kValue || which == kInnerHtml || which == kClassName)) && !StringOf(context, value, text))
            return JS_EXCEPTION;
        STILL();
        if (!Charge(page, ByteUnits(text.size())))
            return JS_EXCEPTION;
        STILL();
        Rml::Element* element = self.element;
        switch (which)
        {
        case kId: element->SetId(text); break;
        case kClassName: element->SetClassNames(text); break;
        case kType:
            if (rmlui_dynamic_cast<Rml::ElementFormControlInput*>(element) != nullptr || element->GetTagName() == "button")
                SetAttributeOf(element, "type", text);
            break;
        case kValue:
        {
            SuppressChange suppress(page, element);
            if (auto* control = rmlui_dynamic_cast<Rml::ElementFormControl*>(element))
            {
                if (control->GetValue() != text)
                    control->SetValue(text);
                if (page.focusedControl.get() == element)
                    page.focusedValue = text;
            }
            else
                SetAttributeOf(element, "value", text);
            break;
        }
        case kInnerHtml:
        {
            if (!CanChangeChildren(element))
                return JS_ThrowTypeError(context, "this element keeps its children");
            // What the HTML makes can nest as deep as a page.
            if (DepthOf(element) >= kMaxTreeDepth)
                return JS_ThrowRangeError(context, "elements nest too deep");
            if (!DetachHeldChildren(page, self.node, element))
                return Expired(page) ? ThrowInterrupted(context) : JS_ThrowTypeError(context, "the element is gone");
            if (!ClearChildren(page, self.node, element))
                return Expired(page) ? ThrowInterrupted(context) : JS_ThrowTypeError(context, "the element is gone");
            element->SetInnerRML(text);
            page.touched++;
            STILL();
            if (!Charge(page, UnitsOf(page, element)))
            {
                element->SetInnerRML("");
                return JS_EXCEPTION;
            }

            break;
        }
        default: return JS_ThrowTypeError(context, "the property cannot be set");
        }

        return JS_UNDEFINED;
    }

    JSValue GetAttribute(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        STRING(name, ARGUMENT(0));
        STILL();
        Rml::Variant* value = self.element->GetAttribute(Lower(name));
        return value != nullptr ? String(context, value->Get<Rml::String>()) : JS_NULL;
    }

    JSValue HasAttribute(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        STRING(name, ARGUMENT(0));
        STILL();
        return JS_NewBool(context, self.element->GetAttribute(Lower(name)) != nullptr);
    }

    JSValue SetAttribute(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        STRING(name, ARGUMENT(0));
        STRING(value, ARGUMENT(1));
        STILL();
        if (name.empty() || name.size() > 256)
            return JS_ThrowTypeError(context, "not an attribute name");
        if (!Charge(*self.page, std::max<size_t>(1, ByteUnits(name.size() + value.size()))))
            return JS_EXCEPTION;
        STILL();
        std::string lower = Lower(name);
        if (lower == "checked")
            MarkClickCheckedWritten(*self.page, self.element);
        std::optional<SuppressChange> suppress;
        if (lower == "value" || lower == "checked" || lower == "selected")
            suppress.emplace(*self.page, self.element, lower == "selected" && self.element->GetTagName() == "option" ? ParentOf(self.element) : nullptr);
        SetAttributeOf(self.element, lower, value);
        if (lower == "value" && self.page->focusedControl.get() == self.element)
            self.page->focusedValue = static_cast<Rml::ElementFormControl*>(self.element)->GetValue();
        return JS_UNDEFINED;
    }

    JSValue RemoveAttribute(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        STRING(name, ARGUMENT(0));
        STILL();
        name = Lower(name);
        if (name == "checked")
            MarkClickCheckedWritten(*self.page, self.element);
        if (self.element->GetAttribute(name) != nullptr)
        {
            std::optional<SuppressChange> suppress;
            if (name == "value" || name == "checked" || name == "selected")
                suppress.emplace(*self.page, self.element, name == "selected" && self.element->GetTagName() == "option" ? ParentOf(self.element) : nullptr);
            self.element->RemoveAttribute(name);
            if (name == "value" && self.page->focusedControl.get() == self.element)
                self.page->focusedValue = static_cast<Rml::ElementFormControl*>(self.element)->GetValue();
        }
        return JS_UNDEFINED;
    }

    JSValue Focus(JSContext* context, JSValueConst thisValue, int, JSValueConst*)
    {
        SELF();
        self.element->Focus();
        return JS_UNDEFINED;
    }

    JSValue Blur(JSContext* context, JSValueConst thisValue, int, JSValueConst*)
    {
        SELF();
        self.element->Blur();
        return JS_UNDEFINED;
    }

    JSValue Click(JSContext* context, JSValueConst thisValue, int, JSValueConst*)
    {
        SELF();
        self.element->Click();
        return JS_UNDEFINED;
    }

    JSValue GetRect(JSContext* context, JSValueConst thisValue, int, JSValueConst*)
    {
        SELF();
        Rml::Vector2f at = self.element->GetAbsoluteOffset(Rml::BoxArea::Border);
        Rml::Vector2f size = self.element->GetBox().GetSize(Rml::BoxArea::Border);
        const std::pair<const char*, float> values[] = { { "x", at.x }, { "y", at.y }, { "left", at.x }, { "top", at.y },
            { "width", size.x }, { "height", size.y }, { "right", at.x + size.x }, { "bottom", at.y + size.y } };
        JSValue rect = JS_NewObject(context);
        for (const auto& [name, value] : values)
            JS_SetPropertyStr(context, rect, name, JS_NewFloat64(context, value));
        return rect;
    }

    // ---- style, computedStyle, classList, dataset: objects of their own, which keep their node ----

    struct Held
    {
        JSValue node;
    };

    void HeldFinalizer(JSRuntime* runtime, JSValueConst value)
    {
        JSClassID id = JS_GetClassID(value);
        if (auto* held = static_cast<Held*>(JS_GetOpaque(value, id)))
        {
            JS_FreeValueRT(runtime, held->node);
            delete held;
        }
    }

    void HeldMark(JSRuntime* runtime, JSValueConst value, JS_MarkFunc* mark)
    {
        if (auto* held = static_cast<Held*>(JS_GetOpaque(value, JS_GetClassID(value))))
            JS_MarkValue(runtime, held->node, mark);
    }

    JSValue MakeHeld(JSContext* context, JSValueConst node, JSClassID id)
    {
        JSValue object = JS_NewObjectClass(context, (int)id);
        if (!JS_IsException(object))
            JS_SetOpaque(object, new Held{ JS_DupValue(context, node) });
        return object;
    }

    JSValueConst NodeOfHeld(JSValueConst value, JSClassID id)
    {
        auto* held = static_cast<Held*>(JS_GetOpaque(value, id));
        return held != nullptr ? held->node : JS_UNDEFINED;
    }

    void SetStyle(NodeData* node, Rml::Element* element, const std::string& name, const std::string& value)
    {
        if (value.empty())
        {
            element->RemoveProperty(name);
            if (node != nullptr && name.compare(0, 2, "--") == 0)
                node->customStyleUnits.erase(name);
            return;
        }

        if (name == "decorator" || name == "mask-image" || name == "fill-image" || name.compare(0, 2, "--") == 0)
            element->writers.TouchFiles();
        if (element->SetProperty(name, value) && node != nullptr && name.compare(0, 2, "--") == 0)
            node->customStyleUnits[name] = std::max<size_t>(1, ByteUnits(name.size() + value.size()));
    }

    std::string StyleValue(Rml::Element* element, const std::string& name)
    {
        const Rml::Property* property = element->GetLocalProperty(name);
        return property != nullptr ? property->ToString() : "";
    }

    std::string FormatNumber(float v)
    {
        char buf[64];
        std::snprintf(buf, sizeof(buf), "%g", (double)v);
        return buf;
    }

    std::string FormatPx(float v)
    {
        char buf[64];
        std::snprintf(buf, sizeof(buf), "%gpx", (double)v);
        return buf;
    }

    std::string FormatColor(Rml::Colourb c)
    {
        char buf[80];
        if (c.alpha == 255)
            std::snprintf(buf, sizeof(buf), "rgb(%u, %u, %u)", (unsigned)c.red, (unsigned)c.green, (unsigned)c.blue);
        else
            std::snprintf(buf, sizeof(buf), "rgba(%u, %u, %u, %.3g)", (unsigned)c.red, (unsigned)c.green, (unsigned)c.blue, (double)c.alpha / 255.0);
        return buf;
    }

    std::string FormatLength(Rml::Style::LengthPercentage v, float base, bool non_negative = false)
    {
        if (v.type == Rml::Style::LengthPercentage::Percentage)
        {
            if (base >= 0.0f)
                return FormatPx(v.value * base / 100.0f);
            return FormatNumber(v.value) + "%";
        }
        if (v.type == Rml::Style::LengthPercentage::Calc && v.calc != nullptr)
        {
            if (base >= 0.0f)
            {
                const float px = Rml::ResolveValue(v, base);
                return FormatPx(non_negative ? std::max(0.0f, px) : px);
            }
            return weft::calc::SourceOf(v.calc);
        }

        return FormatPx(v.value);
    }

    std::string FormatLengthAuto(Rml::Style::LengthPercentageAuto v, float base, bool non_negative = false)
    {
        if (v.type == Rml::Style::LengthPercentageAuto::Auto)
            return "auto";
        if (v.type == Rml::Style::LengthPercentageAuto::Percentage)
        {
            if (base >= 0.0f)
                return FormatPx(v.value * base / 100.0f);
            return FormatNumber(v.value) + "%";
        }
        if (v.type == Rml::Style::LengthPercentageAuto::Calc && v.calc != nullptr)
        {
            if (base >= 0.0f)
            {
                const float px = Rml::ResolveValue(v, base);
                return FormatPx(non_negative ? std::max(0.0f, px) : px);
            }
            return weft::calc::SourceOf(v.calc);
        }

        return FormatPx(v.value);
    }

    std::string FormatOverflow(Rml::Style::Overflow o)
    {
        switch (o)
        {
        case Rml::Style::Overflow::Hidden: return "hidden";
        case Rml::Style::Overflow::Auto: return "auto";
        case Rml::Style::Overflow::Scroll: return "scroll";
        default: return "visible";
        }
    }

    std::string ComputedStyleValue(Rml::Element* element, const std::string& name)
    {
        const Rml::ComputedValues& cv = element->GetComputedValues();
        const Rml::Vector2f cb = element->GetContainingBlock();
        const Rml::Box& box = element->GetBox();

        if (name == "overflow")
        {
            std::string ox = FormatOverflow(cv.overflow_x()), oy = FormatOverflow(cv.overflow_y());
            return ox == oy ? ox : ox + " " + oy;
        }
        if (name == "direction")
        {
            switch (cv.direction())
            {
            case Rml::Style::Direction::Ltr: return "ltr";
            case Rml::Style::Direction::Rtl: return "rtl";
            default: return "auto";
            }
        }

        const Rml::PropertyId id = Rml::StyleSheetSpecification::GetPropertyId(name);
        switch (id)
        {
        case Rml::PropertyId::Display:
            switch (cv.display())
            {
            case Rml::Style::Display::None: return "none";
            case Rml::Style::Display::Block: return "block";
            case Rml::Style::Display::Inline: return "inline";
            case Rml::Style::Display::InlineBlock: return "inline-block";
            case Rml::Style::Display::FlowRoot: return "flow-root";
            case Rml::Style::Display::Flex: return "flex";
            case Rml::Style::Display::InlineFlex: return "inline-flex";
            case Rml::Style::Display::Table: return "table";
            case Rml::Style::Display::InlineTable: return "inline-table";
            case Rml::Style::Display::TableRow: return "table-row";
            case Rml::Style::Display::TableRowGroup: return "table-row-group";
            case Rml::Style::Display::TableColumn: return "table-column";
            case Rml::Style::Display::TableColumnGroup: return "table-column-group";
            case Rml::Style::Display::TableCell: return "table-cell";
            default: return "";
            }
        case Rml::PropertyId::Position:
            switch (cv.position())
            {
            case Rml::Style::Position::Relative: return "relative";
            case Rml::Style::Position::Absolute: return "absolute";
            case Rml::Style::Position::Fixed: return "fixed";
            default: return "static";
            }
        case Rml::PropertyId::Visibility: return cv.visibility() == Rml::Style::Visibility::Hidden ? "hidden" : "visible";
        case Rml::PropertyId::Float:
            switch (cv.float_())
            {
            case Rml::Style::Float::Left: return "left";
            case Rml::Style::Float::Right: return "right";
            default: return "none";
            }
        case Rml::PropertyId::Clear:
            switch (cv.clear())
            {
            case Rml::Style::Clear::Left: return "left";
            case Rml::Style::Clear::Right: return "right";
            case Rml::Style::Clear::Both: return "both";
            default: return "none";
            }
        case Rml::PropertyId::BoxSizing: return cv.box_sizing() == Rml::Style::BoxSizing::BorderBox ? "border-box" : "content-box";
        case Rml::PropertyId::OverflowX: return FormatOverflow(cv.overflow_x());
        case Rml::PropertyId::OverflowY: return FormatOverflow(cv.overflow_y());
        case Rml::PropertyId::Width:
            if (cv.width().type == Rml::Style::LengthPercentageAuto::Auto)
                return cv.display() == Rml::Style::Display::Inline ? "auto" : FormatPx(box.GetSize(cv.box_sizing() == Rml::Style::BoxSizing::BorderBox ? Rml::BoxArea::Border : Rml::BoxArea::Content).x);
            return FormatLengthAuto(cv.width(), cb.x, true);
        case Rml::PropertyId::Height:
            if (cv.height().type == Rml::Style::LengthPercentageAuto::Auto)
                return cv.display() == Rml::Style::Display::Inline ? "auto" : FormatPx(box.GetSize(cv.box_sizing() == Rml::Style::BoxSizing::BorderBox ? Rml::BoxArea::Border : Rml::BoxArea::Content).y);
            return FormatLengthAuto(cv.height(), cb.y, true);
        case Rml::PropertyId::MinWidth: return FormatLength(cv.min_width(), cb.x, true);
        case Rml::PropertyId::MinHeight: return FormatLength(cv.min_height(), cb.y, true);
        case Rml::PropertyId::MaxWidth:
            return cv.max_width().type == Rml::Style::LengthPercentage::Length && cv.max_width().value >= FLT_MAX * 0.5f ? "none" : FormatLength(cv.max_width(), cb.x, true);
        case Rml::PropertyId::MaxHeight:
            return cv.max_height().type == Rml::Style::LengthPercentage::Length && cv.max_height().value >= FLT_MAX * 0.5f ? "none" : FormatLength(cv.max_height(), cb.y, true);
        case Rml::PropertyId::MarginTop: return FormatLengthAuto(cv.margin_top(), cb.x);
        case Rml::PropertyId::MarginRight: return FormatLengthAuto(cv.margin_right(), cb.x);
        case Rml::PropertyId::MarginBottom: return FormatLengthAuto(cv.margin_bottom(), cb.x);
        case Rml::PropertyId::MarginLeft: return FormatLengthAuto(cv.margin_left(), cb.x);
        case Rml::PropertyId::PaddingTop: return FormatLength(cv.padding_top(), cb.x, true);
        case Rml::PropertyId::PaddingRight: return FormatLength(cv.padding_right(), cb.x, true);
        case Rml::PropertyId::PaddingBottom: return FormatLength(cv.padding_bottom(), cb.x, true);
        case Rml::PropertyId::PaddingLeft: return FormatLength(cv.padding_left(), cb.x, true);
        case Rml::PropertyId::Top: return FormatLengthAuto(cv.top(), cb.y);
        case Rml::PropertyId::Right: return FormatLengthAuto(cv.right(), cb.x);
        case Rml::PropertyId::Bottom: return FormatLengthAuto(cv.bottom(), cb.y);
        case Rml::PropertyId::Left: return FormatLengthAuto(cv.left(), cb.x);
        case Rml::PropertyId::BorderTopWidth: return FormatPx(cv.border_top_width());
        case Rml::PropertyId::BorderRightWidth: return FormatPx(cv.border_right_width());
        case Rml::PropertyId::BorderBottomWidth: return FormatPx(cv.border_bottom_width());
        case Rml::PropertyId::BorderLeftWidth: return FormatPx(cv.border_left_width());
        case Rml::PropertyId::BorderTopColor: return FormatColor(cv.border_top_color());
        case Rml::PropertyId::BorderRightColor: return FormatColor(cv.border_right_color());
        case Rml::PropertyId::BorderBottomColor: return FormatColor(cv.border_bottom_color());
        case Rml::PropertyId::BorderLeftColor: return FormatColor(cv.border_left_color());
        case Rml::PropertyId::BorderTopLeftRadius: return FormatPx(cv.border_top_left_radius());
        case Rml::PropertyId::BorderTopRightRadius: return FormatPx(cv.border_top_right_radius());
        case Rml::PropertyId::BorderBottomRightRadius: return FormatPx(cv.border_bottom_right_radius());
        case Rml::PropertyId::BorderBottomLeftRadius: return FormatPx(cv.border_bottom_left_radius());
        case Rml::PropertyId::Color: return FormatColor(cv.color());
        case Rml::PropertyId::BackgroundColor: return FormatColor(cv.background_color());
        case Rml::PropertyId::ImageColor: return FormatColor(cv.image_color());
        case Rml::PropertyId::Opacity: return FormatNumber(cv.opacity());
        case Rml::PropertyId::ZIndex: return cv.z_index().type == Rml::Style::NumberAuto::Auto ? "auto" : FormatNumber(cv.z_index().value);
        case Rml::PropertyId::FontSize: return FormatPx(cv.font_size());
        case Rml::PropertyId::FontStyle: return cv.font_style() == Rml::Style::FontStyle::Italic ? "italic" : "normal";
        case Rml::PropertyId::FontWeight: return std::to_string((int)cv.font_weight());
        case Rml::PropertyId::FontFamily: return cv.font_family();
        case Rml::PropertyId::LineHeight: return FormatPx(cv.line_height().value);
        case Rml::PropertyId::PointerEvents: return cv.pointer_events() == Rml::Style::PointerEvents::None ? "none" : "auto";
        case Rml::PropertyId::TextAlign:
            switch (cv.text_align())
            {
            case Rml::Style::TextAlign::Right: return "right";
            case Rml::Style::TextAlign::Center: return "center";
            case Rml::Style::TextAlign::Justify: return "justify";
            default: return "left";
            }
        case Rml::PropertyId::TextDecoration:
            switch (cv.text_decoration())
            {
            case Rml::Style::TextDecoration::Underline: return "underline";
            case Rml::Style::TextDecoration::Overline: return "overline";
            case Rml::Style::TextDecoration::LineThrough: return "line-through";
            default: return "none";
            }
        case Rml::PropertyId::TextTransform:
            switch (cv.text_transform())
            {
            case Rml::Style::TextTransform::Capitalize: return "capitalize";
            case Rml::Style::TextTransform::Uppercase: return "uppercase";
            case Rml::Style::TextTransform::Lowercase: return "lowercase";
            default: return "none";
            }
        case Rml::PropertyId::WhiteSpace:
            switch (cv.white_space())
            {
            case Rml::Style::WhiteSpace::Pre: return "pre";
            case Rml::Style::WhiteSpace::Nowrap: return "nowrap";
            case Rml::Style::WhiteSpace::Prewrap: return "pre-wrap";
            case Rml::Style::WhiteSpace::Preline: return "pre-line";
            default: return "normal";
            }
        case Rml::PropertyId::WordBreak:
            switch (cv.word_break())
            {
            case Rml::Style::WordBreak::BreakAll: return "break-all";
            case Rml::Style::WordBreak::BreakWord: return "break-word";
            default: return "normal";
            }
        case Rml::PropertyId::FlexDirection:
            switch (cv.flex_direction())
            {
            case Rml::Style::FlexDirection::RowReverse: return "row-reverse";
            case Rml::Style::FlexDirection::Column: return "column";
            case Rml::Style::FlexDirection::ColumnReverse: return "column-reverse";
            default: return "row";
            }
        case Rml::PropertyId::FlexWrap:
            switch (cv.flex_wrap())
            {
            case Rml::Style::FlexWrap::Wrap: return "wrap";
            case Rml::Style::FlexWrap::WrapReverse: return "wrap-reverse";
            default: return "nowrap";
            }
        case Rml::PropertyId::JustifyContent:
            switch (cv.justify_content())
            {
            case Rml::Style::JustifyContent::FlexEnd: return "flex-end";
            case Rml::Style::JustifyContent::Center: return "center";
            case Rml::Style::JustifyContent::SpaceBetween: return "space-between";
            case Rml::Style::JustifyContent::SpaceAround: return "space-around";
            case Rml::Style::JustifyContent::SpaceEvenly: return "space-evenly";
            default: return "flex-start";
            }
        case Rml::PropertyId::AlignItems:
            switch (cv.align_items())
            {
            case Rml::Style::AlignItems::FlexStart: return "flex-start";
            case Rml::Style::AlignItems::FlexEnd: return "flex-end";
            case Rml::Style::AlignItems::Center: return "center";
            case Rml::Style::AlignItems::Baseline: return "baseline";
            default: return "stretch";
            }
        case Rml::PropertyId::AlignContent:
            switch (cv.align_content())
            {
            case Rml::Style::AlignContent::FlexStart: return "flex-start";
            case Rml::Style::AlignContent::FlexEnd: return "flex-end";
            case Rml::Style::AlignContent::Center: return "center";
            case Rml::Style::AlignContent::SpaceBetween: return "space-between";
            case Rml::Style::AlignContent::SpaceAround: return "space-around";
            case Rml::Style::AlignContent::SpaceEvenly: return "space-evenly";
            default: return "stretch";
            }
        case Rml::PropertyId::AlignSelf:
            switch (cv.align_self())
            {
            case Rml::Style::AlignSelf::FlexStart: return "flex-start";
            case Rml::Style::AlignSelf::FlexEnd: return "flex-end";
            case Rml::Style::AlignSelf::Center: return "center";
            case Rml::Style::AlignSelf::Baseline: return "baseline";
            case Rml::Style::AlignSelf::Stretch: return "stretch";
            default: return "auto";
            }
        case Rml::PropertyId::FlexGrow: return FormatNumber(cv.flex_grow());
        case Rml::PropertyId::FlexShrink: return FormatNumber(cv.flex_shrink());
        case Rml::PropertyId::FlexBasis: return FormatLengthAuto(cv.flex_basis(), cb.x, true);
        case Rml::PropertyId::RowGap: return FormatLength(cv.row_gap(), cb.y, true);
        case Rml::PropertyId::ColumnGap: return FormatLength(cv.column_gap(), cb.x, true);
        case Rml::PropertyId::Cursor: return cv.cursor();
        case Rml::PropertyId::RmlUi_Direction:
            switch (cv.direction())
            {
            case Rml::Style::Direction::Ltr: return "ltr";
            case Rml::Style::Direction::Rtl: return "rtl";
            default: return "auto";
            }
        default:
            break;
        }

        if (id != Rml::PropertyId::Invalid || name.compare(0, 2, "--") == 0)
        {
            if (const Rml::Property* property = element->GetProperty(name))
                return property->ToString();
        }

        return "";
    }

    std::string CssText(Rml::Element* element)
    {
        std::string text;
        for (const auto& [id, property] : element->GetLocalStyleProperties())
            text += Rml::StyleSheetSpecification::GetPropertyName(id) + ": " + property.ToString() + "; ";
        return text;
    }

    void SetCssText(Rml::Element* element, const std::string& text)
    {
        std::vector<Rml::PropertyId> set;
        for (const auto& [id, property] : element->GetLocalStyleProperties())
            set.push_back(id);
        for (Rml::PropertyId id : set)
            element->RemoveProperty(id);
        element->RemoveAttribute("style");
        if (!text.empty())
            SetAttributeOf(element, "style", text);
    }

    JSValue GetStyleObjectProperty(JSContext* context, JSValueConst object, JSAtom atom, bool computed)
    {
        const JSClassID classId = computed ? g_computedStyleClass : g_styleClass;
        JSValue prototype = JS_GetClassProto(context, classId);
        int has = JS_HasProperty(context, prototype, atom);
        JSValue result = JS_UNDEFINED;
        if (has > 0)
            result = JS_GetProperty(context, prototype, atom);
        else if (has == 0)
        {
            JSValue key = JS_AtomToValue(context, atom);
            if (JS_IsException(key))
                result = JS_EXCEPTION;
            else if (JS_IsString(key))
            {
                std::string property;
                if (!StringOf(context, key, property))
                    result = JS_EXCEPTION;
                else
                {
                    Self self(context, NodeOfHeld(object, classId));
                    if (!self)
                        result = JS_EXCEPTION;
                    else if (computed)
                        result = String(context, property == "cssText" ? "" : ComputedStyleValue(self.element, CssName(property)));
                    else
                        result = String(context, property == "cssText" ? CssText(self.element) : StyleValue(self.element, CssName(property)));
                }
            }

            JS_FreeValue(context, key);
        }

        JS_FreeValue(context, prototype);
        return has < 0 ? JS_EXCEPTION : result;
    }

    JSValue GetStyleProperty(JSContext* context, JSValueConst object, JSAtom atom, JSValueConst)
    {
        return GetStyleObjectProperty(context, object, atom, false);
    }

    int SetStyleProperty(JSContext* context, JSValueConst object, JSAtom atom, JSValueConst value, JSValueConst, int)
    {
        JSValue key = JS_AtomToValue(context, atom);
        if (JS_IsException(key))
            return -1;
        if (!JS_IsString(key))
        {
            JS_FreeValue(context, key);
            return 0;
        }

        std::string property, text;
        bool read = StringOf(context, key, property);
        JS_FreeValue(context, key);
        if (!read || (!JS_IsNull(value) && !JS_IsUndefined(value) && !StringOf(context, value, text)))
            return -1;
        size_t cost = text.empty() ? 0 : std::max<size_t>(1, ByteUnits(property.size() + text.size()));
        Self self(context, NodeOfHeld(object, g_styleClass));
        if (!self || (cost > 0 && !Charge(*self.page, cost)))
            return -1;
        if (self.node->element.get() != self.element)
            return 1;
        if (property == "cssText")
            SetCssText(self.element, text);
        else
            SetStyle(self.node, self.element, CssName(property), text);
        return 1;
    }

    JSClassExoticMethods g_styleExotic = { nullptr, nullptr, nullptr, nullptr, nullptr, GetStyleProperty, SetStyleProperty };

    enum StyleMethod { kSetProperty, kRemoveProperty, kGetPropertyValue };

    JSValue CallStyle(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv, int which)
    {
        STRING(name, ARGUMENT(0));
        std::string value;
        if (which == kSetProperty && !JS_IsNull(ARGUMENT(1)) && !JS_IsUndefined(ARGUMENT(1)) && !StringOf(context, ARGUMENT(1), value))
            return JS_EXCEPTION;
        size_t cost = which == kSetProperty && !value.empty() ? std::max<size_t>(1, ByteUnits(name.size() + value.size())) : 0;
        Self self(context, NodeOfHeld(thisValue, g_styleClass));
        if (!self || (cost > 0 && !Charge(*self.page, cost)))
            return JS_EXCEPTION;
        STILL();
        if (which == kGetPropertyValue)
            return String(context, StyleValue(self.element, name));
        SetStyle(self.node, self.element, name, value);
        return JS_UNDEFINED;
    }

    enum ClassMethod { kAdd, kRemoveClass, kToggle, kHas };

    JSValue CallClassList(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv, int which)
    {
        std::vector<std::string> names;
        for (int i = 0; i < (which == kToggle || which == kHas ? std::min(argc, 1) : std::min(argc, 64)); i++)
        {
            STRING(name, argv[i]);
            names.push_back(std::move(name));
        }

        bool forced = which == kToggle && argc > 1 && !JS_IsUndefined(argv[1]);
        bool force = forced && JS_ToBool(context, argv[1]) > 0;
        Self self(context, NodeOfHeld(thisValue, g_classListClass));
        if (!self)
            return JS_EXCEPTION;
        bool result = false;
        for (const std::string& name : names)
        {
            if (which == kHas)
                return JS_NewBool(context, self.element->IsClassSet(name));
            result = which == kAdd || (which == kToggle && (forced ? force : !self.element->IsClassSet(name)));
            if (result && !Charge(*self.page, std::max<size_t>(1, ByteUnits(name.size()))))
                return JS_EXCEPTION;
            STILL();
            self.element->SetClass(name, result);
        }

        return which == kToggle || which == kHas ? JS_NewBool(context, result) : JS_UNDEFINED;
    }

    JSValue GetComputedStyleProperty(JSContext* context, JSValueConst object, JSAtom atom, JSValueConst)
    {
        return GetStyleObjectProperty(context, object, atom, true);
    }

    int SetComputedStyleProperty(JSContext* context, JSValueConst, JSAtom, JSValueConst, JSValueConst, int flags)
    {
        if ((flags & (JS_PROP_THROW | JS_PROP_THROW_STRICT)) != 0)
        {
            JS_ThrowTypeError(context, "computed style is read-only");
            return -1;
        }

        return 0; // read-only: no-op in sloppy mode
    }

    JSClassExoticMethods g_computedStyleExotic = { nullptr, nullptr, nullptr, nullptr, nullptr, GetComputedStyleProperty, SetComputedStyleProperty };

    JSValue CallComputedStyle(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv, int which)
    {
        if (which != kGetPropertyValue)
            return JS_ThrowTypeError(context, "computed style is read-only");
        STRING(name, ARGUMENT(0));
        Self self(context, NodeOfHeld(thisValue, g_computedStyleClass));
        if (!self)
            return JS_EXCEPTION;
        STILL();
        return String(context, ComputedStyleValue(self.element, name));
    }

    JSValue GetComputedStyle(JSContext* context, JSValueConst, int argc, JSValueConst* argv)
    {
        Page& page = *PageOf(context);
        if (Expired(page))
            return ThrowInterrupted(context);
        Self self(context, ARGUMENT(0));
        if (!self)
            return JS_EXCEPTION;
        if (IsText(self.element) || self.node->comment || self.node->fragment)
            return JS_ThrowTypeError(context, "not an element");
        if (argc > 1 && !JS_IsNull(argv[1]) && !JS_IsUndefined(argv[1]))
        {
            std::string pseudo;
            if (!StringOf(context, argv[1], pseudo, 64))
                return JS_EXCEPTION;
            if (!pseudo.empty())
                return JS_ThrowTypeError(context, "pseudo-element computed styles are not supported");
        }

        return MakeHeld(context, argv[0], g_computedStyleClass);
    }

    // ---- dataset (DOMStringMap) ----

    // fooBar -> data-foo-bar. Returns false when the name contains a hyphen followed by a lowercase ASCII letter (SyntaxError per spec).
    bool DataAttrName(const std::string& prop, std::string& out)
    {
        if (prop.size() > 250)
            return false;
        out = "data-";
        for (size_t i = 0; i < prop.size(); i++)
        {
            char c = prop[i];
            if (c == '-' && i + 1 < prop.size() && prop[i + 1] >= 'a' && prop[i + 1] <= 'z')
                return false;
            if (c >= 'A' && c <= 'Z')
            {
                out += '-';
                out += (char)(c - 'A' + 'a');
            }
            else
                out += c;
        }

        return true;
    }

    // data-foo-bar -> fooBar
    std::string DataPropName(const std::string& attr)
    {
        std::string prop;
        for (size_t i = 5; i < attr.size(); i++)
        {
            if (attr[i] == '-' && i + 1 < attr.size() && attr[i + 1] >= 'a' && attr[i + 1] <= 'z')
            {
                prop += (char)(attr[i + 1] - 'a' + 'A');
                i++;
            }
            else
                prop += attr[i];
        }

        return prop;
    }

    int DatasetGetOwnProperty(JSContext* context, JSPropertyDescriptor* desc, JSValueConst object, JSAtom prop)
    {
        std::string name, attr;
        JSValue key = JS_AtomToValue(context, prop);
        if (JS_IsException(key))
            return -1;
        bool isStr = JS_IsString(key);
        bool got = isStr && StringOf(context, key, name, 256);
        JS_FreeValue(context, key);
        if (!isStr)
            return 0;
        if (!got)
            return -1;
        if (!DataAttrName(name, attr))
            return 0;
        Self self(context, NodeOfHeld(object, g_datasetClass));
        if (!self)
            return -1;
        const Rml::Variant* value = self.element->GetAttribute(attr);
        if (value == nullptr)
            return 0;
        if (desc != nullptr)
        {
            desc->flags = JS_PROP_C_W_E;
            desc->value = String(context, value->Get<Rml::String>());
            desc->getter = JS_UNDEFINED;
            desc->setter = JS_UNDEFINED;
        }

        return 1;
    }

    int DatasetGetOwnPropertyNames(JSContext* context, JSPropertyEnum** ptab, uint32_t* plen, JSValueConst object)
    {
        Self self(context, NodeOfHeld(object, g_datasetClass));
        if (!self)
            return -1;
        std::vector<std::string> names;
        for (const auto& [attr, value] : self.element->GetAttributes())
            if (attr.compare(0, 5, "data-") == 0)
                names.push_back(DataPropName(attr));
        if (names.empty())
        {
            *ptab = nullptr;
            *plen = 0;
            return 0;
        }

        auto* tab = static_cast<JSPropertyEnum*>(js_malloc(context, sizeof(JSPropertyEnum) * names.size()));
        if (tab == nullptr)
            return -1;
        for (size_t i = 0; i < names.size(); i++)
        {
            tab[i].is_enumerable = true;
            tab[i].atom = JS_NewAtomLen(context, names[i].data(), names[i].size());
            if (tab[i].atom == JS_ATOM_NULL)
            {
                for (size_t j = 0; j < i; j++)
                    JS_FreeAtom(context, tab[j].atom);
                js_free(context, tab);
                return -1;
            }
        }

        *ptab = tab;
        *plen = (uint32_t)names.size();
        return 0;
    }

    int DatasetDeleteProperty(JSContext* context, JSValueConst object, JSAtom prop)
    {
        std::string name, attr;
        JSValue key = JS_AtomToValue(context, prop);
        if (JS_IsException(key))
            return -1;
        bool isStr = JS_IsString(key);
        bool got = isStr && StringOf(context, key, name, 256);
        JS_FreeValue(context, key);
        if (!isStr)
            return 1;
        if (!got)
            return -1;
        Self self(context, NodeOfHeld(object, g_datasetClass));
        if (!self)
            return -1;
        if (DataAttrName(name, attr) && self.element->GetAttribute(attr) != nullptr)
            self.element->RemoveAttribute(attr);
        return 1;
    }

    int DatasetDefineOwnProperty(JSContext* context, JSValueConst object, JSAtom prop, JSValueConst val, JSValueConst, JSValueConst, int flags)
    {
        if ((flags & (JS_PROP_HAS_GET | JS_PROP_HAS_SET)) != 0 || (flags & JS_PROP_HAS_VALUE) == 0)
            return 0;
        std::string name, attr, text;
        JSValue key = JS_AtomToValue(context, prop);
        if (JS_IsException(key))
            return -1;
        bool isStr = JS_IsString(key);
        bool got = isStr && StringOf(context, key, name, 256);
        JS_FreeValue(context, key);
        if (!isStr)
            return 0;
        if (!got)
            return -1;
        if (!DataAttrName(name, attr))
        {
            JS_ThrowSyntaxError(context, "invalid dataset property name");
            return -1;
        }

        if (!StringOf(context, val, text))
            return -1;
        Self self(context, NodeOfHeld(object, g_datasetClass));
        if (!self || !Charge(*self.page, std::max<size_t>(1, ByteUnits(attr.size() + text.size()))))
            return -1;
        if (self.node->element.get() != self.element)
            return 1;
        SetAttributeOf(self.element, attr, text);
        return 1;
    }

    JSClassExoticMethods g_datasetExotic = { DatasetGetOwnProperty, DatasetGetOwnPropertyNames, DatasetDeleteProperty, DatasetDefineOwnProperty, nullptr, nullptr, nullptr };

    JSValue GetStyleObject(JSContext* context, JSValueConst thisValue, int which)
    {
        SELF();
        JSValue& kept = which == 0 ? self.node->style : which == 1 ? self.node->classList : self.node->dataset;
        JSClassID cls = which == 0 ? g_styleClass : which == 1 ? g_classListClass : g_datasetClass;
        if (JS_IsUndefined(kept))
        {
            JSValue made = MakeHeld(context, thisValue, cls);
            if (JS_IsException(made))
                return made;
            kept = made;
        }

        return JS_DupValue(context, kept);
    }

    JSValue SetStyleObject(JSContext* context, JSValueConst thisValue, JSValueConst value, int)
    {
        SELF();
        STRING(text, value);
        STILL();
        if (!Charge(*self.page, ByteUnits(text.size())))
            return JS_EXCEPTION;
        STILL();
        SetCssText(self.element, text);
        return JS_UNDEFINED;
    }

    // ---- Events ----

    struct EventSpec
    {
        const char* dom;
        const char* rml;
        int synthetic;
        bool bubbles;
        bool cancelable;
    };

    // The types of event a page can hear: the DOM's name, RmlUi's (null when synthesized from other RmlUi events),
    // synthetic index (-1 if direct), whether it bubbles, and whether it is cancelable.
    // A page may not name new ones to RmlUi, which has room for only so many.
    constexpr EventSpec kEventNames[] = {
        { "click",         "click",         -1,              true,  true  },
        { "dblclick",      "dblclick",      -1,              true,  true  },
        { "mousedown",     "mousedown",     -1,              true,  true  },
        { "mouseup",       "mouseup",       -1,              true,  true  },
        { "mousemove",     "mousemove",     -1,              true,  true  },
        { "mouseover",     "mouseover",     -1,              true,  true  },
        { "mouseout",      "mouseout",      -1,              true,  true  },
        { "mouseenter",    nullptr,         kSynEnter,       false, false },
        { "mouseleave",    nullptr,         kSynLeave,       false, false },
        { "contextmenu",   nullptr,         kSynContextMenu, true,  true  },
        { "wheel",         "mousescroll",   -1,              true,  true  },
        { "keydown",       "keydown",       -1,              true,  true  },
        { "keyup",         "keyup",         -1,              true,  true  },
        { "textinput",     "textinput",     -1,              true,  true  },
        { "input",         nullptr,         kSynInput,       true,  false },
        { "change",        nullptr,         kSynChange,      true,  false },
        { "submit",        "submit",        -1,              true,  true  },
        { "focus",         "focus",         -1,              false, false },
        { "blur",          "blur",          -1,              false, false },
        { "focusin",       nullptr,         kSynFocusIn,     true,  false },
        { "focusout",      nullptr,         kSynFocusOut,    true,  false },
        { "scroll",        "scroll",        -1,              false, false },
        { "resize",        "resize",        -1,              false, false },
        { "dragstart",     "dragstart",     -1,              true,  true  },
        { "drag",          "drag",          -1,              true,  true  },
        { "dragend",       "dragend",       -1,              true,  false },
        { "dragover",      "dragover",      -1,              true,  true  },
        { "dragdrop",      "dragdrop",      -1,              true,  true  },
        { "dragout",       "dragout",       -1,              true,  false },
        { "animationend",  "animationend",  -1,              true,  false },
        { "transitionend", "transitionend", -1,              true,  false },
        { "load",          "load",          -1,              false, false },
        { "unload",        "unload",        -1,              false, false },
    };
    constexpr int kEventCount = (int)(sizeof(kEventNames) / sizeof(kEventNames[0]));

    const EventSpec* FindEvent(std::string_view type)
    {
        for (const EventSpec& spec : kEventNames)
            if (type == spec.dom)
                return &spec;
        return nullptr;
    }

    int SyntheticIndex(const std::string& type)
    {
        const EventSpec* spec = FindEvent(type);
        return spec != nullptr ? spec->synthetic : -1;
    }

    bool IsBubblingEvent(const std::string& type)
    {
        const EventSpec* spec = FindEvent(type);
        return spec != nullptr ? spec->bubbles : true;
    }

    bool IsCancelableEvent(const std::string& type)
    {
        const EventSpec* spec = FindEvent(type);
        return spec != nullptr ? spec->cancelable : false;
    }

    int RmlPhaseToDom(Rml::EventPhase phase)
    {
        switch (phase)
        {
        case Rml::EventPhase::Capture: return 1;
        case Rml::EventPhase::Target: return 2;
        case Rml::EventPhase::Bubble: return 3;
        default: return 0;
        }
    }

    const char* RmlNameOf(const std::string& type)
    {
        const EventSpec* spec = FindEvent(type);
        return spec != nullptr ? spec->rml : nullptr;
    }

    Listening* ListeningOf(NodeData* node, const std::string& type, bool capture)
    {
        for (auto& listening : node->listening)
            if (listening->type == type && listening->capture == capture)
                return listening.get();
        return nullptr;
    }

    bool Same(JSValueConst a, JSValueConst b) { return JS_VALUE_GET_TAG(a) == JS_VALUE_GET_TAG(b) && JS_VALUE_GET_PTR(a) == JS_VALUE_GET_PTR(b); }

    void SeedEnterLeave(Page& page)
    {
        if (page.enterLeaveSeeded)
            return;
        page.enterLeaveSeeded = true;
        Rml::Context* ctx = page.document->GetContext();
        Rml::Element* hovered = IsContextAlive(ctx) ? ctx->GetHoverElement() : nullptr;
        for (Rml::Element* e = NormalizeTarget(page, hovered); e != nullptr; e = ParentOf(e))
        {
            page.entered.push_back(e->GetObserverPtr());
            if (e == page.document)
                break;
        }
    }

    uint64_t AddCallback(Page& page, NodeData* node, Rml::Element* element, const std::string& type, bool capture, JSValueConst function, bool once, bool handler, bool windowHandler, bool passive)
    {
        Listening* listening = ListeningOf(node, type, capture);
        if (listening == nullptr)
        {
            node->listening.push_back(std::make_unique<Listening>());
            listening = node->listening.back().get();
            listening->type = type;
            listening->capture = capture;
        }

        uint64_t id = page.nextCallback++;
        listening->callbacks.push_back({ id, JS_DupValue(page.context, function), once, handler, windowHandler, passive });
        page.listeners++;
        if (int syn = SyntheticIndex(type); syn >= 0)
        {
            if (syn == kSynEnter || syn == kSynLeave)
                SeedEnterLeave(page);
            page.syntheticCounts[syn]++;
        }

        const char* rml = RmlNameOf(type);
        if (listening->rml == nullptr && rml != nullptr && !node->fragment)
        {
            auto* listener = new RmlListener();
            listener->node = node;
            listener->listening = listening;
            listening->rml = listener;
            element->AddEventListener(rml, listener, capture);
        }

        return id;
    }

    void DetachEmptyListening(NodeData* node, Listening* target)
    {
        if (node == nullptr || target == nullptr || !target->callbacks.empty() || target->dispatching > 0)
            return;
        if (target->rml != nullptr && node->element)
            node->element->RemoveEventListener(RmlNameOf(target->type), target->rml, target->capture);
        for (size_t i = 0; i < node->listening.size(); i++)
        {
            if (node->listening[i].get() == target)
            {
                node->listening.erase(node->listening.begin() + (std::ptrdiff_t)i);
                break;
            }
        }
    }

    void RemoveCallback(Page& page, NodeData* node, Listening& listening, size_t at)
    {
        JSValue function = listening.callbacks[at].function;
        listening.callbacks.erase(listening.callbacks.begin() + (std::ptrdiff_t)at);
        page.listeners--;
        if (int syn = SyntheticIndex(listening.type); syn >= 0 && page.syntheticCounts[syn] > 0)
            page.syntheticCounts[syn]--;
        JS_FreeValue(page.context, function);
        DetachEmptyListening(node, &listening);
    }

    // ---- AbortController / AbortSignal ----

    AbortSignalData* SignalOf(JSValueConst value) { return static_cast<AbortSignalData*>(JS_GetOpaque(value, g_abortSignalClass)); }

    void AbortSignalFinalizer(JSRuntime* runtime, JSValueConst value)
    {
        auto* data = SignalOf(value);
        if (data == nullptr)
            return;
        if (Page* page = static_cast<Page*>(JS_GetRuntimeOpaque(runtime)))
        {
            if (page->abortBindings >= data->bindings.size())
                page->abortBindings -= data->bindings.size();
            else
                page->abortBindings = 0;
        }
        for (AbortListener& listener : data->listeners)
            JS_FreeValueRT(runtime, listener.function);
        JS_FreeValueRT(runtime, data->reason);
        JS_FreeValueRT(runtime, data->onabort);
        delete data;
    }

    void AbortSignalMark(JSRuntime* runtime, JSValueConst value, JS_MarkFunc* mark)
    {
        auto* data = SignalOf(value);
        if (data == nullptr)
            return;
        JS_MarkValue(runtime, data->reason, mark);
        JS_MarkValue(runtime, data->onabort, mark);
        for (const AbortListener& listener : data->listeners)
            JS_MarkValue(runtime, listener.function, mark);
    }

    void AbortControllerFinalizer(JSRuntime* runtime, JSValueConst value)
    {
        if (auto* data = static_cast<AbortControllerData*>(JS_GetOpaque(value, g_abortControllerClass)))
        {
            JS_FreeValueRT(runtime, data->signal);
            delete data;
        }
    }

    void AbortControllerMark(JSRuntime* runtime, JSValueConst value, JS_MarkFunc* mark)
    {
        if (auto* data = static_cast<AbortControllerData*>(JS_GetOpaque(value, g_abortControllerClass)))
            JS_MarkValue(runtime, data->signal, mark);
    }

    JSValue MakeAbortError(JSContext* context)
    {
        JSValue error = JS_NewError(context);
        if (!JS_IsException(error))
        {
            JS_SetPropertyStr(context, error, "name", JS_NewString(context, "AbortError"));
            JS_SetPropertyStr(context, error, "message", JS_NewString(context, "The operation was aborted."));
        }

        return error;
    }

    JSValue MakeAbortSignal(JSContext* context, Page& page)
    {
        JSValue object = JS_NewObjectClass(context, (int)g_abortSignalClass);
        if (JS_IsException(object))
            return object;
        auto* data = new AbortSignalData();
        data->page = &page;
        data->reason = JS_UNDEFINED;
        data->onabort = JS_NULL;
        JS_SetOpaque(object, data);
        return object;
    }

    JSValue AbortSignalConstructor(JSContext* context, JSValueConst, int, JSValueConst*)
    {
        return JS_ThrowTypeError(context, "Illegal constructor");
    }

    bool FireAbort(JSContext* context, Page& page, JSValueConst signalObj, AbortSignalData* signal, JSValueConst reason)
    {
        if (signal->aborted)
            return true;
        signal->aborted = true;
        JS_FreeValue(context, signal->reason);
        signal->reason = JS_IsUndefined(reason) ? MakeAbortError(context) : JS_DupValue(context, reason);

        // Detach all DOM event listeners bound to this signal in a single pass per node/type/phase.
        std::vector<AbortBinding> bindings = std::move(signal->bindings);
        signal->bindings.clear();
        if (page.abortBindings >= bindings.size())
            page.abortBindings -= bindings.size();
        else
            page.abortBindings = 0;
        std::unordered_map<NodeData*, std::unordered_map<std::string_view, std::vector<uint64_t>>> byNode[2];
        for (const AbortBinding& binding : bindings)
        {
            if (Expired(page))
            {
                ThrowInterrupted(context);
                return false;
            }

            Rml::Element* element = binding.element.get();
            if (element == nullptr)
                continue;
            NodeData* node = Found(page, element);
            if (node == nullptr)
                continue;
            byNode[binding.capture ? 1 : 0][node][binding.type].push_back(binding.callbackId);
        }

        // Defer freeing callback JSValues until after all node pointers have been processed, in case a finalizer destroys another node.
        std::vector<JSValue> toFree;
        bool interrupted = false;
        for (int capture = 0; capture < 2 && !interrupted; capture++)
        {
            for (auto& [node, byType] : byNode[capture])
            {
                if (Expired(page))
                {
                    interrupted = true;
                    break;
                }

                for (size_t li = 0; li < node->listening.size(); )
                {
                    Listening* listening = node->listening[li].get();
                    if (listening->capture != (capture != 0))
                    {
                        li++;
                        continue;
                    }
                    auto found = byType.find(listening->type);
                    if (found == byType.end())
                    {
                        li++;
                        continue;
                    }
                    std::vector<uint64_t>& ids = found->second;
                    std::sort(ids.begin(), ids.end());
                    int syn = SyntheticIndex(listening->type);
                    size_t write = 0;
                    for (size_t read = 0; read < listening->callbacks.size(); read++)
                    {
                        Callback& cb = listening->callbacks[read];
                        if (std::binary_search(ids.begin(), ids.end(), cb.id))
                        {
                            page.listeners--;
                            if (syn >= 0 && page.syntheticCounts[syn] > 0)
                                page.syntheticCounts[syn]--;
                            toFree.push_back(cb.function);
                        }
                        else
                        {
                            if (write != read)
                                listening->callbacks[write] = std::move(cb);
                            write++;
                        }
                    }

                    listening->callbacks.resize(write);
                    size_t before = node->listening.size();
                    DetachEmptyListening(node, listening);
                    if (node->listening.size() == before)
                        li++;
                }
            }
        }

        FreeValues(context, toFree);
        if (interrupted)
        {
            ThrowInterrupted(context);
            return false;
        }

        // Fire the 'abort' event on signal listeners and onabort.
        JSValue heldSignal = JS_DupValue(context, signalObj);
        JSValue eventObj = JS_NewObjectClass(context, (int)g_eventClass);
        if (JS_IsException(eventObj))
        {
            ReportException(page);
            JS_FreeValue(context, heldSignal);
            return true;
        }

        auto* evData = new EventData();
        evData->trusted = true;
        JS_SetOpaque(eventObj, evData);
        JS_DefinePropertyValueStr(context, eventObj, "type", JS_NewString(context, "abort"), JS_PROP_C_W_E);
        JS_DefinePropertyValueStr(context, eventObj, "target", JS_DupValue(context, heldSignal), JS_PROP_C_W_E);
        JS_DefinePropertyValueStr(context, eventObj, "currentTarget", JS_DupValue(context, heldSignal), JS_PROP_C_W_E);
        JS_DefinePropertyValueStr(context, eventObj, "eventPhase", JS_NewInt32(context, 2), JS_PROP_C_W_E);
        JS_DefinePropertyValueStr(context, eventObj, "timeStamp", JS_NewFloat64(context, GameSeconds() * 1000.0), JS_PROP_C_W_E);

        if (JS_IsFunction(context, signal->onabort))
        {
            JSValue fn = JS_DupValue(context, signal->onabort);
            JSValueConst arg = eventObj;
            JSValue res = JS_Call(context, fn, heldSignal, 1, &arg);
            if (JS_IsException(res))
                ReportException(page);
            JS_FreeValue(context, res);
            JS_FreeValue(context, fn);
        }

        std::vector<std::pair<uint64_t, JSValue>> run;
        for (const AbortListener& l : signal->listeners)
            run.emplace_back(l.id, JS_DupValue(context, l.function));
        for (const auto& [id, fn] : run)
        {
            if (page.off || page.destroyed || Expired(page) || evData->stopped)
                break;
            size_t at = 0;
            while (at < signal->listeners.size() && signal->listeners[at].id != id)
                at++;
            if (at == signal->listeners.size())
                continue;
            if (signal->listeners[at].once)
            {
                JSValue old = signal->listeners[at].function;
                signal->listeners.erase(signal->listeners.begin() + (std::ptrdiff_t)at);
                JS_FreeValue(context, old);
            }

            JSValueConst arg = eventObj;
            JSValue res;
            if (JS_IsFunction(context, fn))
                res = JS_Call(context, fn, heldSignal, 1, &arg);
            else
            {
                JSValue handle = JS_GetPropertyStr(context, fn, "handleEvent");
                if (JS_IsException(handle))
                {
                    ReportException(page);
                    res = JS_UNDEFINED;
                }
                else
                    res = JS_IsFunction(context, handle) ? JS_Call(context, handle, fn, 1, &arg) : JS_UNDEFINED;
                JS_FreeValue(context, handle);
            }

            if (JS_IsException(res))
                ReportException(page);
            JS_FreeValue(context, res);
        }

        for (const auto& [id, fn] : run)
            JS_FreeValue(context, fn);
        JS_SetPropertyStr(context, eventObj, "currentTarget", JS_NULL);
        JS_SetPropertyStr(context, eventObj, "eventPhase", JS_NewInt32(context, 0));
        JS_FreeValue(context, eventObj);
        JS_FreeValue(context, heldSignal);
        return true;
    }

    JSValue AbortSignalGet(JSContext* context, JSValueConst thisValue, int which)
    {
        AbortSignalData* signal = SignalOf(thisValue);
        if (signal == nullptr)
            return JS_ThrowTypeError(context, "not an AbortSignal");
        if (which == 0)
            return JS_NewBool(context, signal->aborted);
        if (which == 1)
            return JS_DupValue(context, signal->reason);
        return JS_DupValue(context, signal->onabort);
    }

    JSValue AbortSignalSetOnAbort(JSContext* context, JSValueConst thisValue, JSValueConst value, int)
    {
        AbortSignalData* signal = SignalOf(thisValue);
        if (signal == nullptr)
            return JS_ThrowTypeError(context, "not an AbortSignal");
        JS_FreeValue(context, signal->onabort);
        signal->onabort = JS_IsFunction(context, value) ? JS_DupValue(context, value) : JS_NULL;
        return JS_UNDEFINED;
    }

    JSValue AbortSignalThrowIfAborted(JSContext* context, JSValueConst thisValue, int, JSValueConst*)
    {
        AbortSignalData* signal = SignalOf(thisValue);
        if (signal == nullptr)
            return JS_ThrowTypeError(context, "not an AbortSignal");
        if (signal->aborted)
            return JS_Throw(context, JS_DupValue(context, signal->reason));
        return JS_UNDEFINED;
    }

    JSValue AbortSignalStaticAbort(JSContext* context, JSValueConst, int argc, JSValueConst* argv)
    {
        Page& page = *PageOf(context);
        if (Expired(page))
            return ThrowInterrupted(context);
        JSValue obj = MakeAbortSignal(context, page);
        if (JS_IsException(obj))
            return obj;
        auto* data = SignalOf(obj);
        data->aborted = true;
        data->reason = (argc > 0 && !JS_IsUndefined(argv[0])) ? JS_DupValue(context, argv[0]) : MakeAbortError(context);
        return obj;
    }

    JSValue AbortSignalListen(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv, int add)
    {
        if (Expired(*PageOf(context)))
            return ThrowInterrupted(context);
        AbortSignalData* signal = SignalOf(thisValue);
        if (signal == nullptr)
            return JS_ThrowTypeError(context, "not an AbortSignal");
        STRING(type, ARGUMENT(0));
        JSValueConst fn = ARGUMENT(1);
        bool once = false;
        JSValueConst options = ARGUMENT(2);
        if (JS_IsObject(options))
        {
            JSValue v = JS_GetPropertyStr(context, options, "once");
            if (JS_IsException(v))
                return JS_EXCEPTION;
            int b = JS_ToBool(context, v);
            JS_FreeValue(context, v);
            if (b < 0)
                return JS_EXCEPTION;
            once = b > 0;
        }

        if (type != "abort" || !JS_IsObject(fn))
            return JS_UNDEFINED;
        for (size_t i = 0; i < signal->listeners.size(); i++)
        {
            if (!Same(signal->listeners[i].function, fn))
                continue;
            if (add == 0)
            {
                JSValue old = signal->listeners[i].function;
                signal->listeners.erase(signal->listeners.begin() + (std::ptrdiff_t)i);
                JS_FreeValue(context, old);
            }

            return JS_UNDEFINED;
        }

        if (add == 0)
            return JS_UNDEFINED;
        if (signal->listeners.size() >= kMaxListeners)
            return JS_ThrowRangeError(context, "too many abort listeners");
        signal->listeners.push_back({ signal->nextId++, JS_DupValue(context, fn), once });
        return JS_UNDEFINED;
    }

    JSValue AbortControllerConstructor(JSContext* context, JSValueConst, int, JSValueConst*)
    {
        Page& page = *PageOf(context);
        if (Expired(page))
            return ThrowInterrupted(context);
        JSValue signal = MakeAbortSignal(context, page);
        if (JS_IsException(signal))
            return signal;
        JSValue controller = JS_NewObjectClass(context, (int)g_abortControllerClass);
        if (JS_IsException(controller))
        {
            JS_FreeValue(context, signal);
            return controller;
        }

        JS_SetOpaque(controller, new AbortControllerData{ signal });
        return controller;
    }

    JSValue AbortControllerGetSignal(JSContext* context, JSValueConst thisValue, int)
    {
        auto* data = static_cast<AbortControllerData*>(JS_GetOpaque(thisValue, g_abortControllerClass));
        if (data == nullptr)
            return JS_ThrowTypeError(context, "not an AbortController");
        return JS_DupValue(context, data->signal);
    }

    JSValue AbortControllerAbort(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        Page& page = *PageOf(context);
        if (Expired(page))
            return ThrowInterrupted(context);
        auto* data = static_cast<AbortControllerData*>(JS_GetOpaque(thisValue, g_abortControllerClass));
        if (data == nullptr)
            return JS_ThrowTypeError(context, "not an AbortController");
        AbortSignalData* signal = SignalOf(data->signal);
        if (signal != nullptr && !signal->aborted && !FireAbort(context, page, data->signal, signal, ARGUMENT(0)))
            return JS_EXCEPTION;
        return JS_UNDEFINED;
    }

    JSValue ListenOn(JSContext* context, Self& self, int argc, JSValueConst* argv, bool add)
    {
        STRING(type, ARGUMENT(0));
        JSValueConst function = ARGUMENT(1);
        bool capture = false, once = false, passive = false;
        JSValue signalVal = JS_UNDEFINED;
        JSValueConst options = ARGUMENT(2);
        if (JS_IsObject(options))
        {
            JSValue value = JS_GetPropertyStr(context, options, "capture");
            if (JS_IsException(value))
                return JS_EXCEPTION;
            int b = JS_ToBool(context, value);
            JS_FreeValue(context, value);
            if (b < 0)
                return JS_EXCEPTION;
            capture = b > 0;

            value = JS_GetPropertyStr(context, options, "once");
            if (JS_IsException(value))
                return JS_EXCEPTION;
            b = JS_ToBool(context, value);
            JS_FreeValue(context, value);
            if (b < 0)
                return JS_EXCEPTION;
            once = b > 0;

            value = JS_GetPropertyStr(context, options, "passive");
            if (JS_IsException(value))
                return JS_EXCEPTION;
            b = JS_ToBool(context, value);
            JS_FreeValue(context, value);
            if (b < 0)
                return JS_EXCEPTION;
            passive = b > 0;

            if (add)
            {
                value = JS_GetPropertyStr(context, options, "signal");
                if (JS_IsException(value))
                    return JS_EXCEPTION;
                if (!JS_IsUndefined(value) && !JS_IsNull(value))
                {
                    if (SignalOf(value) == nullptr)
                    {
                        JS_FreeValue(context, value);
                        return JS_ThrowTypeError(context, "signal is not an AbortSignal");
                    }

                    signalVal = value;
                }
                else
                    JS_FreeValue(context, value);
            }
        }
        else
        {
            int b = JS_ToBool(context, options);
            if (b < 0)
                return JS_EXCEPTION;
            capture = b > 0;
        }

        if (self.node->element.get() != self.element)
        {
            JS_FreeValue(context, signalVal);
            return JS_ThrowTypeError(context, "the element is gone");
        }

        if (!JS_IsObject(function) || type.size() > 64)
        {
            JS_FreeValue(context, signalVal);
            return JS_UNDEFINED;
        }

        if (add && !JS_IsUndefined(signalVal))
        {
            AbortSignalData* signal = SignalOf(signalVal);
            if (signal != nullptr && signal->aborted)
            {
                JS_FreeValue(context, signalVal);
                return JS_UNDEFINED;
            }
        }

        Page& page = *self.page;
        if (Listening* listening = ListeningOf(self.node, type, capture))
        {
            for (size_t i = 0; i < listening->callbacks.size(); i++)
            {
                if (listening->callbacks[i].handler || !Same(listening->callbacks[i].function, function))
                    continue;
                if (!add)
                    RemoveCallback(page, self.node, *listening, i);
                JS_FreeValue(context, signalVal);
                return JS_UNDEFINED;
            }
        }

        if (!add)
        {
            JS_FreeValue(context, signalVal);
            return JS_UNDEFINED;
        }

        if (page.listeners >= kMaxListeners)
        {
            JS_FreeValue(context, signalVal);
            return JS_ThrowRangeError(context, "the page has too many event listeners");
        }

        AbortSignalData* signal = !JS_IsUndefined(signalVal) ? SignalOf(signalVal) : nullptr;
        if (signal != nullptr && page.abortBindings >= kMaxListeners)
        {
            JS_FreeValue(context, signalVal);
            return JS_ThrowRangeError(context, "the page has too many AbortSignal listener bindings");
        }

        uint64_t id = AddCallback(page, self.node, self.element, type, capture, function, once, false, false, passive);
        if (signal != nullptr)
        {
            page.abortBindings++;
            signal->bindings.push_back({ self.element->GetObserverPtr(), type, capture, id });
        }
        JS_FreeValue(context, signalVal);

        return JS_UNDEFINED;
    }

    JSValue AddEventListener(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        return ListenOn(context, self, argc, argv, true);
    }

    JSValue RemoveEventListener(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        return ListenOn(context, self, argc, argv, false);
    }

    // The on<name> properties.
    JSValue GetHandler(JSContext* context, JSValueConst thisValue, int which)
    {
        SELF();
        const bool windowHandler = which >= kEventCount;
        const int eventIndex = windowHandler ? which - kEventCount : which;
        if (Listening* listening = ListeningOf(self.node, kEventNames[eventIndex].dom, false))
            for (const Callback& callback : listening->callbacks)
                if (callback.handler && callback.windowHandler == windowHandler)
                    return JS_DupValue(context, callback.function);
        return JS_NULL;
    }

    JSValue SetHandler(JSContext* context, JSValueConst thisValue, JSValueConst value, int which)
    {
        SELF();
        Page& page = *self.page;
        const bool windowHandler = which >= kEventCount;
        const int eventIndex = windowHandler ? which - kEventCount : which;
        const char* type = kEventNames[eventIndex].dom;
        if (Listening* listening = ListeningOf(self.node, type, false))
        {
            for (size_t i = 0; i < listening->callbacks.size(); i++)
            {
                if (!listening->callbacks[i].handler || listening->callbacks[i].windowHandler != windowHandler)
                    continue;
                if (JS_IsFunction(context, value))
                {
                    // In its place among the listeners.
                    JSValue old = listening->callbacks[i].function;
                    listening->callbacks[i].function = JS_DupValue(context, value);
                    JS_FreeValue(context, old);
                }
                else
                    RemoveCallback(page, self.node, *listening, i);
                return JS_UNDEFINED;
            }
        }

        if (JS_IsFunction(context, value))
        {
            AddCallback(page, self.node, self.element, type, false, value, false, true, windowHandler, false);
            if (Listening* listening = ListeningOf(self.node, type, false))
            {
                size_t documentAt = listening->callbacks.size();
                size_t windowAt = listening->callbacks.size();
                for (size_t i = 0; i < listening->callbacks.size(); i++)
                {
                    const Callback& callback = listening->callbacks[i];
                    if (!callback.handler)
                        continue;
                    if (callback.windowHandler)
                        windowAt = i;
                    else
                        documentAt = i;
                }
                if (windowAt < documentAt && documentAt < listening->callbacks.size())
                    std::rotate(listening->callbacks.begin() + (std::ptrdiff_t)windowAt, listening->callbacks.begin() + (std::ptrdiff_t)documentAt,
                        listening->callbacks.begin() + (std::ptrdiff_t)documentAt + 1);
            }
        }
        return JS_UNDEFINED;
    }

    JSValue GetDocumentHandler(JSContext* context, JSValueConst, int which)
    {
        Page& page = *PageOf(context);
        if (Expired(page))
            return ThrowInterrupted(context);
        JSValue body = Wrap(page, page.document);
        if (JS_IsException(body))
            return body;
        JSValue result = GetHandler(context, body, which);
        JS_FreeValue(context, body);
        return result;
    }

    JSValue SetDocumentHandler(JSContext* context, JSValueConst, JSValueConst value, int which)
    {
        Page& page = *PageOf(context);
        if (Expired(page))
            return ThrowInterrupted(context);
        JSValue body = Wrap(page, page.document);
        if (JS_IsException(body))
            return body;
        JSValue result = SetHandler(context, body, value, which);
        JS_FreeValue(context, body);
        return result;
    }

    EventData* EventOf(JSValueConst value) { return static_cast<EventData*>(JS_GetOpaque(value, g_eventClass)); }

    void EventFinalizer(JSRuntime*, JSValueConst value) { delete EventOf(value); }

    enum EventMethod { kPreventDefault, kStopPropagation, kStopImmediate, kInitEvent };

    JSValue CallEvent(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv, int which)
    {
        if (Page* page = PageOf(context); page != nullptr && Expired(*page))
            return ThrowInterrupted(context);
        EventData* data = EventOf(thisValue);
        if (data == nullptr)
            return JS_ThrowTypeError(context, "not an event");
        if (which == kPreventDefault)
        {
            if (!data->cancelable)
                return JS_UNDEFINED;
            if (data->inPassive)
            {
                if (Page* page = PageOf(context))
                    LogOnce(*page, Rml::Log::LT_WARNING, page->url + ": ignored preventDefault() inside a passive event listener");
                return JS_UNDEFINED;
            }

            data->prevented = true;
        }
        else if (which == kStopPropagation)
        {
            data->propagationStopped = true;
            if (data->event != nullptr)
                data->event->StopPropagation();
        }
        else if (which == kStopImmediate)
        {
            data->stopped = true;
            data->propagationStopped = true;
            if (data->event != nullptr)
                data->event->StopImmediatePropagation();
        }
        else if (which == kInitEvent)
        {
            if (data->dispatching)
                return JS_UNDEFINED;
            std::string type;
            if (!StringOf(context, ARGUMENT(0), type, 256))
                return JS_EXCEPTION;
            bool bubbles = false, cancelable = false;
            if (argc > 1)
            {
                int b = JS_ToBool(context, argv[1]);
                if (b < 0)
                    return JS_EXCEPTION;
                bubbles = b > 0;
            }

            if (argc > 2)
            {
                int b = JS_ToBool(context, argv[2]);
                if (b < 0)
                    return JS_EXCEPTION;
                cancelable = b > 0;
            }

            data->bubbles = bubbles;
            data->cancelable = cancelable;
            data->prevented = false;
            if (JS_SetPropertyStr(context, thisValue, "type", String(context, type)) < 0)
                return JS_EXCEPTION;
        }

        return JS_UNDEFINED;
    }

    JSValue GetEventFlag(JSContext* context, JSValueConst thisValue, int which)
    {
        EventData* data = EventOf(thisValue);
        if (data == nullptr)
            return JS_ThrowTypeError(context, "not an event");
        switch (which)
        {
        case 0: return JS_NewBool(context, data->prevented);
        case 1: return JS_NewBool(context, data->bubbles);
        case 2: return JS_NewBool(context, data->cancelable);
        case 3: return JS_NewBool(context, data->composed);
        default: return JS_NewBool(context, data->trusted);
        }
    }

    JSValue NewEventObject(JSContext* context, JSValueConst proto, const std::string& type, bool bubbles, bool cancelable, bool composed, bool custom, JSValue detail)
    {
        JSValue object = JS_NewObjectProtoClass(context, proto, g_eventClass);
        if (JS_IsException(object))
        {
            JS_FreeValue(context, detail);
            return object;
        }

        auto* data = new EventData();
        data->bubbles = bubbles;
        data->cancelable = cancelable;
        data->composed = composed;
        data->trusted = false;
        JS_SetOpaque(object, data);
        JS_DefinePropertyValueStr(context, object, "type", String(context, type), JS_PROP_C_W_E);
        JS_DefinePropertyValueStr(context, object, "target", JS_NULL, JS_PROP_C_W_E);
        JS_DefinePropertyValueStr(context, object, "currentTarget", JS_NULL, JS_PROP_C_W_E);
        JS_DefinePropertyValueStr(context, object, "relatedTarget", JS_NULL, JS_PROP_C_W_E);
        JS_DefinePropertyValueStr(context, object, "eventPhase", JS_NewInt32(context, 0), JS_PROP_C_W_E);
        JS_DefinePropertyValueStr(context, object, "timeStamp", JS_NewFloat64(context, GameSeconds() * 1000.0), JS_PROP_C_W_E);
        if (custom)
            JS_DefinePropertyValueStr(context, object, "detail", detail, JS_PROP_C_W_E);
        else
            JS_FreeValue(context, detail);
        return object;
    }

    JSValue CreateEvent(JSContext* context, Page& page, int argc, JSValueConst* argv)
    {
        std::string kind;
        if (!StringOf(context, ARGUMENT(0), kind, 64))
            return JS_EXCEPTION;
        std::string lower = Lower(kind);
        bool custom = lower == "customevent";
        if (!custom && lower != "event" && lower != "events" && lower != "htmlevents" && lower != "uievent" && lower != "uievents" && lower != "mouseevent" && lower != "mouseevents")
            return JS_ThrowTypeError(context, "unsupported event interface");
        JSValue proto = custom ? JS_DupValue(context, page.customEventProto) : JS_GetClassProto(context, g_eventClass);
        JSValue object = NewEventObject(context, proto, "", false, false, false, custom, JS_NULL);
        JS_FreeValue(context, proto);
        return object;
    }

    JSValue ConstructEvent(JSContext* context, JSValueConst newTarget, int argc, JSValueConst* argv, bool custom)
    {
        Page& page = *PageOf(context);
        if (Expired(page))
            return ThrowInterrupted(context);
        if (argc < 1)
            return JS_ThrowTypeError(context, "an event needs a type");
        std::string type;
        if (!StringOf(context, argv[0], type, 256))
            return JS_EXCEPTION;
        bool bubbles = false, cancelable = false, composed = false;
        JSValue detail = JS_NULL;
        if (argc > 1 && JS_IsObject(argv[1]))
        {
            JSValue v = JS_GetPropertyStr(context, argv[1], "bubbles");
            if (JS_IsException(v))
                return JS_EXCEPTION;
            int b = JS_ToBool(context, v);
            JS_FreeValue(context, v);
            if (b < 0)
                return JS_EXCEPTION;
            bubbles = b > 0;

            v = JS_GetPropertyStr(context, argv[1], "cancelable");
            if (JS_IsException(v))
                return JS_EXCEPTION;
            b = JS_ToBool(context, v);
            JS_FreeValue(context, v);
            if (b < 0)
                return JS_EXCEPTION;
            cancelable = b > 0;

            v = JS_GetPropertyStr(context, argv[1], "composed");
            if (JS_IsException(v))
                return JS_EXCEPTION;
            b = JS_ToBool(context, v);
            JS_FreeValue(context, v);
            if (b < 0)
                return JS_EXCEPTION;
            composed = b > 0;

            if (custom)
            {
                v = JS_GetPropertyStr(context, argv[1], "detail");
                if (JS_IsException(v))
                    return JS_EXCEPTION;
                if (!JS_IsUndefined(v))
                    detail = v;
                else
                    JS_FreeValue(context, v);
            }
        }

        JSValue proto = JS_GetPropertyStr(context, newTarget, "prototype");
        if (JS_IsException(proto))
        {
            JS_FreeValue(context, detail);
            return JS_EXCEPTION;
        }

        if (!JS_IsObject(proto))
        {
            JS_FreeValue(context, proto);
            proto = custom ? JS_DupValue(context, page.customEventProto) : JS_GetClassProto(context, g_eventClass);
        }

        JSValue object = NewEventObject(context, proto, type, bubbles, cancelable, composed, custom, detail);
        JS_FreeValue(context, proto);
        return object;
    }

    JSValue EventConstructor(JSContext* context, JSValueConst newTarget, int argc, JSValueConst* argv)
    {
        return ConstructEvent(context, newTarget, argc, argv, false);
    }

    JSValue CustomEventConstructor(JSContext* context, JSValueConst newTarget, int argc, JSValueConst* argv)
    {
        return ConstructEvent(context, newTarget, argc, argv, true);
    }

    // The DOM's `key` and `code` for a key of RmlUi's.
    std::pair<std::string, std::string> KeyNames(int identifier, bool shift)
    {
        using namespace Rml::Input;
        if (identifier >= KI_0 && identifier <= KI_9)
        {
            std::string digit(1, (char)('0' + identifier - KI_0));
            return { digit, "Digit" + digit };
        }

        if (identifier >= KI_A && identifier <= KI_Z)
        {
            char letter = (char)('A' + identifier - KI_A);
            return { std::string(1, shift ? letter : (char)(letter - 'A' + 'a')), std::string("Key") + letter };
        }

        if (identifier >= KI_F1 && identifier <= KI_F24)
        {
            std::string name = "F" + std::to_string(identifier - KI_F1 + 1);
            return { name, name };
        }

        switch (identifier)
        {
        case KI_SPACE: return { " ", "Space" };
        case KI_RETURN: return { "Enter", "Enter" };
        case KI_NUMPADENTER: return { "Enter", "NumpadEnter" };
        case KI_BACK: return { "Backspace", "Backspace" };
        case KI_TAB: return { "Tab", "Tab" };
        case KI_ESCAPE: return { "Escape", "Escape" };
        case KI_LEFT: return { "ArrowLeft", "ArrowLeft" };
        case KI_RIGHT: return { "ArrowRight", "ArrowRight" };
        case KI_UP: return { "ArrowUp", "ArrowUp" };
        case KI_DOWN: return { "ArrowDown", "ArrowDown" };
        case KI_HOME: return { "Home", "Home" };
        case KI_END: return { "End", "End" };
        case KI_PRIOR: return { "PageUp", "PageUp" };
        case KI_NEXT: return { "PageDown", "PageDown" };
        case KI_INSERT: return { "Insert", "Insert" };
        case KI_DELETE: return { "Delete", "Delete" };
        case KI_LSHIFT: return { "Shift", "ShiftLeft" };
        case KI_RSHIFT: return { "Shift", "ShiftRight" };
        case KI_LCONTROL: return { "Control", "ControlLeft" };
        case KI_RCONTROL: return { "Control", "ControlRight" };
        case KI_LMENU: return { "Alt", "AltLeft" };
        case KI_RMENU: return { "Alt", "AltRight" };
        default: return { "Unidentified", "" };
        }
    }

    // The object of an event, the same for every listener it reaches.
    JSValue EventObject(Page& page, Rml::Event& event)
    {
        JSContext* context = page.context;
        auto* numbered = dynamic_cast<NumberedEvent*>(&event);
        uint64_t serial = numbered != nullptr ? numbered->serial : 0;
        for (const auto& [known, value] : page.events)
            if (known == serial && serial != 0)
                return JS_DupValue(context, value);

        JSValue object = JS_NewObjectClass(context, (int)g_eventClass);
        if (JS_IsException(object))
            return object;
        auto* data = new EventData();
        data->trusted = true;
        data->composed = true;
        JS_SetOpaque(object, data);
        const Rml::Dictionary& parameters = event.GetParameters();
        auto number = [&](const char* key) {
            auto found = parameters.find(key);
            return found != parameters.end() ? found->second.Get<double>(0.0) : 0.0;
        };
        auto text = [&](const char* key) {
            auto found = parameters.find(key);
            return found != parameters.end() ? found->second.Get<Rml::String>() : Rml::String();
        };
        auto set = [&](const char* name, JSValue value) { JS_DefinePropertyValueStr(context, object, name, value, JS_PROP_C_W_E); };
        Rml::Element* target = PublicNode(event.GetTargetElement());
        if (target != nullptr && IsText(target) && ParentOf(target) != nullptr)
            target = ParentOf(target);
        set("target", Wrap(page, target));
        set("currentTarget", JS_NULL);
        set("relatedTarget", JS_NULL);
        set("type", JS_NULL);
        set("eventPhase", JS_NewInt32(context, 0));
        set("timeStamp", JS_NewFloat64(context, GameSeconds() * 1000.0));
        set("clientX", JS_NewFloat64(context, number("mouse_x")));
        set("clientY", JS_NewFloat64(context, number("mouse_y")));
        set("button", JS_NewFloat64(context, number("button")));
        set("ctrlKey", JS_NewBool(context, number("ctrl_key") != 0));
        set("shiftKey", JS_NewBool(context, number("shift_key") != 0));
        set("altKey", JS_NewBool(context, number("alt_key") != 0));
        set("metaKey", JS_NewBool(context, number("meta_key") != 0));
        std::pair<std::string, std::string> key;
        if (parameters.find("key_identifier") != parameters.end())
            key = KeyNames((int)number("key_identifier"), number("shift_key") != 0);
        set("key", String(context, key.first));
        set("code", String(context, key.second));
        set("data", String(context, text("text")));
        set("deltaX", JS_NewFloat64(context, number("wheel_delta_x")));
        set("deltaY", JS_NewFloat64(context, number("wheel_delta_y")));

        if (serial != 0)
        {
            if (page.events.size() >= 4)
            {
                JS_FreeValue(context, page.events.front().second);
                page.events.erase(page.events.begin());
            }

            page.events.emplace_back(serial, JS_DupValue(context, object));
        }

        return object;
    }

    // ---- Entering a page's JavaScript ----

    void Shutdown(Page& page);

    void FreeRejections(Page& page)
    {
        for (auto& [promise, reason] : page.rejections)
        {
            JS_FreeValue(page.context, promise);
            JS_FreeValue(page.context, reason);
        }

        page.rejections.clear();
    }

    // Around everything that runs a script of a page: the time limit, who writes, and afterwards what the script queued and let go of.
    class Entry
    {
    public:
        explicit Entry(Page& page) : page(page)
        {
            if (page.off || page.destroyed || page.context == nullptr)
                return;
            if (g_entries >= kMaxEntries)
            {
                Error(page, "scripts and events call one another too deep");
                return;
            }

            entered = true;
            char here = 0;
            if (g_entries++ == 0)
                g_stackTop = &here;
            if (page.depth++ == 0)
            {
                page.deadline = Now() + page.timeLimit;
                page.timedOut = page.outOfMemory = false;
                page.consoleLeft = kMaxConsole;
            }

            EnterScript();
            writer.emplace(page.writer);
            const uintptr_t top = reinterpret_cast<uintptr_t>(g_stackTop);
            const uintptr_t cur = reinterpret_cast<uintptr_t>(&here);
            size_t used = top > cur ? top - cur : cur - top;
            JS_SetMaxStackSize(page.runtime, used < g_stackLimit ? g_stackLimit - used : 1);
            JS_UpdateStackTop(page.runtime);
        }

        ~Entry()
        {
            if (!entered)
                return;
            if (page.depth == 1)
                Finish();
            writer.reset();
            g_entries--;
            bool gone = --page.depth == 0 && page.destroyed;
            if (page.depth == 0 && !gone && page.off)
                Shutdown(page);
            LeaveScript();
            if (gone && page.pins == 0)
            {
                Shutdown(page);
                delete &page;
            }
        }

        Entry(const Entry&) = delete;
        Entry& operator=(const Entry&) = delete;

        explicit operator bool() const { return entered; }

    private:
        Page& page;
        std::optional<WriterScope> writer;
        bool entered = false;

        void Finish()
        {
            // Microtasks. One that queues another for ever is stopped by the same time limit.
            while (!page.off && JS_IsJobPending(page.runtime))
            {
                if (Expired(page))
                {
                    Error(page, "a script failed: stopped: it ran for more than " + std::to_string((int)page.timeLimit) + " ms (microtasks)");
                    break;
                }

                JSContext* context = nullptr;
                if (JS_ExecutePendingJob(page.runtime, &context) < 0)
                    ReportException(page);
            }

            if (!page.timedOut)
                for (auto& [promise, reason] : page.rejections)
                    ReportError(page, reason);
            FreeRejections(page);

            if (page.timedOut || page.outOfMemory)
            {
                if (++page.strikes >= kMaxStrikes && !page.off)
                {
                    page.off = true;
                    Error(page, "its scripts are turned off: they went over their limits " + std::to_string(kMaxStrikes) + " times");
                }
            }

            // Not under the limits: the engine's own work.
            page.deadline = Now() + 1e9;
            page.timedOut = false;
            if (page.detached > std::max<size_t>(128, page.nodes.size() / 2))
                CollectGarbage(page);
            if (page.touched > page.nodes.size() / 2 + 64)
                Sweep(page);
            page.graveyard.clear();
        }
    };

    // Keeps a Page allocated across a loop of separate Entry calls so a handler closing the document cannot free it mid-loop.
    class Pin
    {
    public:
        explicit Pin(Page& page) : page(page) { page.pins++; }
        ~Pin()
        {
            if (--page.pins == 0 && page.depth == 0 && page.destroyed)
            {
                EnterScript();
                Shutdown(page);
                LeaveScript();
                delete &page;
            }
        }

        Pin(const Pin&) = delete;
        Pin& operator=(const Pin&) = delete;

    private:
        Page& page;
    };

    struct RunItem
    {
        uint64_t id;
        JSValue function;
        bool passive;
        bool windowHandler;
    };

    void InvokeListening(Page& page, JSValueConst current, Listening* callbacks, JSValueConst eventObj, EventData* data)
    {
        if (callbacks == nullptr || callbacks->callbacks.empty())
            return;
        NodeData* ownerNode = callbacks->rml != nullptr ? callbacks->rml->node : nullptr;
        callbacks->dispatching++;
        JSContext* context = page.context;
        std::vector<RunItem> run;
        run.reserve(callbacks->callbacks.size());
        for (const Callback& callback : callbacks->callbacks)
            run.push_back({ callback.id, JS_DupValue(context, callback.function), callback.passive, callback.handler && callback.windowHandler });
        bool prevPassive = data->inPassive;
        for (const RunItem& item : run)
        {
            if (page.off || page.destroyed || Expired(page) || data->stopped)
                break;
            // One that an earlier one removed is not called.
            size_t at = 0;
            while (at < callbacks->callbacks.size() && callbacks->callbacks[at].id != item.id)
                at++;
            if (at == callbacks->callbacks.size())
                continue;
            if (callbacks->callbacks[at].once)
                RemoveCallback(page, ownerNode, *callbacks, at);
            data->inPassive = item.passive;
            JSValueConst argument = eventObj;
            JSValue result;
            if (JS_IsFunction(context, item.function))
            {
                JSValue thisObject = item.windowHandler ? JS_GetGlobalObject(context) : JS_DupValue(context, current);
                result = JS_Call(context, item.function, thisObject, 1, &argument);
                JS_FreeValue(context, thisObject);
            }
            else
            {
                JSValue handle = JS_GetPropertyStr(context, item.function, "handleEvent");
                if (JS_IsException(handle))
                {
                    ReportException(page);
                    result = JS_UNDEFINED;
                }
                else
                    result = JS_IsFunction(context, handle) ? JS_Call(context, handle, item.function, 1, &argument) : JS_UNDEFINED;
                JS_FreeValue(context, handle);
            }

            if (JS_IsException(result))
                ReportException(page);
            JS_FreeValue(context, result);
        }

        data->inPassive = prevPassive;
        for (const RunItem& item : run)
            JS_FreeValue(context, item.function);
        callbacks->dispatching--;
        DetachEmptyListening(ownerNode, callbacks);
    }

    // Dispatches a JS Event object through capture, target, and (if bubbles) bubble phases.
    // Returns true if the event was NOT canceled (!defaultPrevented).
    bool DispatchEventOnNode(Page& page, Rml::Element* targetEl, const std::string& type, JSValueConst eventObj, EventData* data, bool resetPrevented)
    {
        JSContext* context = page.context;
        struct DepthGuard
        {
            int& depth;
            EventData* data;
            explicit DepthGuard(int& d, EventData* ev) : depth(d), data(ev) { depth++; data->dispatching = true; }
            ~DepthGuard() { depth--; data->dispatching = false; }
        } guard(page.dispatchDepth, data);

        // Snapshot propagation path (target at index 0, root at back).
        std::vector<std::pair<NodeData*, JSValue>> path;
        for (Rml::Element* e = targetEl; e != nullptr && !IsContextRoot(e); e = ParentOf(e))
        {
            JSValue wrapped = Wrap(page, e);
            if (JS_IsException(wrapped))
            {
                ReportException(page);
                break;
            }

            auto* n = static_cast<NodeData*>(JS_GetOpaque(wrapped, g_nodeClass));
            if (n != nullptr)
                path.emplace_back(n, wrapped);
            else
                JS_FreeValue(context, wrapped);
            if (e == page.document)
                break;
        }

        if (path.empty())
            return true;

        data->stopped = false;
        data->propagationStopped = false;
        data->inPassive = false;
        if (resetPrevented)
            data->prevented = false;
        JS_SetPropertyStr(context, eventObj, "target", JS_DupValue(context, path[0].second));

        // Capture phase: outermost ancestor down to parent of target.
        for (size_t i = path.size(); i-- > 1;)
        {
            if (page.off || page.destroyed || Expired(page) || data->propagationStopped || data->stopped)
                break;
            if (Listening* cap = ListeningOf(path[i].first, type, true))
            {
                JS_SetPropertyStr(context, eventObj, "eventPhase", JS_NewInt32(context, 1));
                JS_SetPropertyStr(context, eventObj, "currentTarget", JS_DupValue(context, path[i].second));
                InvokeListening(page, path[i].second, cap, eventObj, data);
            }
        }

        // Target phase: capture listeners then bubble listeners on target.
        if (!page.off && !page.destroyed && !Expired(page) && !data->propagationStopped && !data->stopped)
        {
            JS_SetPropertyStr(context, eventObj, "eventPhase", JS_NewInt32(context, 2));
            JS_SetPropertyStr(context, eventObj, "currentTarget", JS_DupValue(context, path[0].second));
            if (Listening* cap = ListeningOf(path[0].first, type, true))
                InvokeListening(page, path[0].second, cap, eventObj, data);
            if (!page.off && !page.destroyed && !Expired(page) && !data->stopped)
                if (Listening* bub = ListeningOf(path[0].first, type, false))
                    InvokeListening(page, path[0].second, bub, eventObj, data);
        }

        // Bubble phase: parent of target up to outermost ancestor.
        if (data->bubbles)
        {
            for (size_t i = 1; i < path.size(); i++)
            {
                if (page.off || page.destroyed || Expired(page) || data->propagationStopped || data->stopped)
                    break;
                if (Listening* bub = ListeningOf(path[i].first, type, false))
                {
                    JS_SetPropertyStr(context, eventObj, "eventPhase", JS_NewInt32(context, 3));
                    JS_SetPropertyStr(context, eventObj, "currentTarget", JS_DupValue(context, path[i].second));
                    InvokeListening(page, path[i].second, bub, eventObj, data);
                }
            }
        }

        JS_SetPropertyStr(context, eventObj, "currentTarget", JS_NULL);
        JS_SetPropertyStr(context, eventObj, "eventPhase", JS_NewInt32(context, 0));
        for (auto& [node, self] : path)
            JS_FreeValue(context, self);
        return !data->prevented;
    }

    // Returns true if preventDefault() was called on a cancelable synthesized event.
    bool DispatchSynthetic(Page& page, Rml::Element* target, const std::string& type, bool bubbles, bool cancelable, Rml::Element* relatedTarget,
        int button, double clientX, double clientY, bool ctrl, bool shift, bool alt, bool meta)
    {
        if (target == nullptr || page.off || page.destroyed || page.dispatchDepth >= kMaxDispatchDepth)
            return false;
        // Fast skip if no node along the propagation path listens for this event type.
        bool needed = false;
        for (Rml::Element* e = target; e != nullptr && !IsContextRoot(e); e = ParentOf(e))
        {
            if (NodeData* n = Found(page, e))
            {
                if (ListeningOf(n, type, true) != nullptr || ((e == target || bubbles) && ListeningOf(n, type, false) != nullptr))
                {
                    needed = true;
                    break;
                }
            }

            if (e == page.document)
                break;
        }

        if (!needed)
            return false;

        Rml::ObserverPtr<Rml::Element> targetObs = target->GetObserverPtr();
        Rml::ObserverPtr<Rml::Element> relatedObs = relatedTarget != nullptr ? relatedTarget->GetObserverPtr() : Rml::ObserverPtr<Rml::Element>{};
        Entry entry(page);
        if (!entry || targetObs.get() == nullptr || Expired(page))
            return false;
        JSContext* context = page.context;
        JSValue eventObj = JS_NewObjectClass(context, (int)g_eventClass);
        if (JS_IsException(eventObj))
        {
            ReportException(page);
            return false;
        }

        auto* data = new EventData();
        data->bubbles = bubbles;
        data->cancelable = cancelable;
        data->composed = true;
        data->trusted = true;
        JS_SetOpaque(eventObj, data);
        auto set = [&](const char* name, JSValue value) { JS_DefinePropertyValueStr(context, eventObj, name, value, JS_PROP_C_W_E); };
        set("type", String(context, type));
        set("target", JS_NULL);
        set("currentTarget", JS_NULL);
        set("relatedTarget", relatedObs.get() != nullptr ? Wrap(page, relatedObs.get()) : JS_NULL);
        set("eventPhase", JS_NewInt32(context, 0));
        set("timeStamp", JS_NewFloat64(context, GameSeconds() * 1000.0));
        set("button", JS_NewInt32(context, button));
        set("clientX", JS_NewFloat64(context, clientX));
        set("clientY", JS_NewFloat64(context, clientY));
        set("ctrlKey", JS_NewBool(context, ctrl));
        set("shiftKey", JS_NewBool(context, shift));
        set("altKey", JS_NewBool(context, alt));
        set("metaKey", JS_NewBool(context, meta));

        bool notPrevented = DispatchEventOnNode(page, targetObs.get(), type, eventObj, data, false);
        JS_FreeValue(context, eventObj);
        return !notPrevented;
    }

    JSValue DispatchEvent(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv)
    {
        SELF();
        Page& page = *self.page;
        EventData* data = EventOf(ARGUMENT(0));
        if (data == nullptr)
            return JS_ThrowTypeError(context, "not an event");
        if (data->dispatching)
            return JS_ThrowTypeError(context, "the event is already being dispatched");
        if (page.dispatchDepth >= kMaxDispatchDepth)
            return JS_ThrowRangeError(context, "events dispatch too deep");
        JSValue typeVal = JS_GetPropertyStr(context, argv[0], "type");
        if (JS_IsException(typeVal))
            return JS_EXCEPTION;
        std::string type;
        bool ok = StringOf(context, typeVal, type, 256);
        JS_FreeValue(context, typeVal);
        if (!ok)
            return JS_EXCEPTION;
        STILL();
        bool notPrevented = DispatchEventOnNode(page, self.element, type, argv[0], data, true);
        return JS_NewBool(context, notPrevented);
    }

    void RmlListener::ProcessEvent(Rml::Event& event)
    {
        if (node == nullptr)
            return;
        Page& page = *node->page;
        if (page.off || page.destroyed || !page.alive || !IsContextAlive(page.document->GetContext()))
            return;
        if (event.GetType() == "change" && (IsChangeSuppressed(page, event) || !IsUserChange(page, event)))
            return;
        if (listening == nullptr || listening->callbacks.empty())
            return;
        Entry entry(page);
        if (!entry || node == nullptr || listening == nullptr || listening->callbacks.empty())
            return;
        JSContext* context = page.context;
        NodeData* mine = node;
        Listening* callbacks = listening;
        std::string domType = callbacks->type;
        bool isCapture = callbacks->capture;
        bool bubbles = IsBubblingEvent(domType);
        Rml::EventPhase phase = event.GetPhase();

        // Snapshot propagation paths before running handlers in case preventDefault() needs to stop RmlUi and finish dispatch in JS.
        Rml::Element* currentEl = mine->element.get();
        std::vector<Rml::ObserverPtr<Rml::Element>> descendants;
        if (phase == Rml::EventPhase::Capture && currentEl != nullptr)
        {
            Rml::Element* targetEl = PublicNode(event.GetTargetElement());
            if (targetEl != nullptr && IsText(targetEl) && ParentOf(targetEl) != nullptr)
                targetEl = ParentOf(targetEl);
            bool reached = false;
            for (Rml::Element* e = targetEl; e != nullptr && !IsContextRoot(e); e = ParentOf(e))
            {
                if (e == currentEl)
                {
                    reached = true;
                    break;
                }

                descendants.push_back(e->GetObserverPtr());
                if (e == page.document)
                    break;
            }

            if (reached)
                std::reverse(descendants.begin(), descendants.end());
            else
                descendants.clear();
        }

        std::vector<Rml::ObserverPtr<Rml::Element>> ancestors;
        if (bubbles && currentEl != nullptr)
        {
            for (Rml::Element* a = ParentOf(currentEl); a != nullptr && !IsContextRoot(a); a = ParentOf(a))
            {
                ancestors.push_back(a->GetObserverPtr());
                if (a == page.document)
                    break;
            }
        }

        JSValue current = JS_DupValue(context, mine->self); // the node and its callbacks stay while they run
        JSValue object = EventObject(page, event);
        if (JS_IsException(object))
            ReportException(page);
        else
        {
            EventData* data = EventOf(object);
            Rml::Event* prevEvent = data->event;
            bool prevBubbles = data->bubbles;
            bool prevCancelable = data->cancelable;
            bool prevDispatching = data->dispatching;
            bool prevPropStopped = data->propagationStopped;
            bool prevStopped = data->stopped;
            JSValue prevCurrent = JS_GetPropertyStr(context, object, "currentTarget");
            if (JS_IsException(prevCurrent)) { JS_FreeValue(context, JS_GetException(context)); prevCurrent = JS_NULL; }
            JSValue prevType = JS_GetPropertyStr(context, object, "type");
            if (JS_IsException(prevType)) { JS_FreeValue(context, JS_GetException(context)); prevType = JS_NULL; }
            JSValue prevPhase = JS_GetPropertyStr(context, object, "eventPhase");
            if (JS_IsException(prevPhase)) { JS_FreeValue(context, JS_GetException(context)); prevPhase = JS_NewInt32(context, 0); }

            data->event = &event;
            data->bubbles = bubbles;
            data->cancelable = IsCancelableEvent(domType);
            data->dispatching = true;
            data->propagationStopped = !event.IsPropagating();
            data->stopped = !event.IsImmediatePropagating();
            if (phase == Rml::EventPhase::Target)
            {
                if (isCapture)
                    data->targetCapRan = true;
                else
                    data->targetBubRan = true;
            }

            JS_SetPropertyStr(context, object, "currentTarget", JS_DupValue(context, current));
            JS_SetPropertyStr(context, object, "type", String(context, domType));
            JS_SetPropertyStr(context, object, "eventPhase", JS_NewInt32(context, RmlPhaseToDom(phase)));

            InvokeListening(page, current, callbacks, object, data);

            auto* numbered = dynamic_cast<const NumberedEvent*>(&event);
            uint64_t serial = numbered != nullptr ? numbered->serial : 0;
            PendingClick* pending = PendingClickOf(serial);
            bool needStop = pending != nullptr && !pending->stopped && event.IsInterruptible()
                && (data->prevented || pending->wroteChecked || data->propagationStopped || data->stopped);
            bool preventStop = data->prevented && !data->propagationStopped && !data->stopped && event.IsInterruptible();

            // RmlUi only exposes StopPropagation/StopImmediatePropagation to cancel default actions (checkbox toggle, wheel scroll, submit, etc.).
            // Stop RmlUi when preventDefault() is called, or when a checkbox/radio click was explicitly written or stopped, then finish JS dispatch/finalization.
            if (preventStop || needStop)
            {
                if (pending != nullptr)
                    pending->stopped = true;
                event.StopImmediatePropagation();
                if (!data->propagationStopped && !data->stopped)
                {
                    auto dispatchNode = [&](Rml::Element* el, bool capturePhase, int domPhase) {
                        if (el == nullptr || page.off || page.destroyed || Expired(page) || data->stopped)
                            return;
                        NodeData* targetNode = Found(page, el);
                        if (targetNode == nullptr)
                            return;
                        Listening* listeners = ListeningOf(targetNode, domType, capturePhase);
                        if (listeners == nullptr || listeners->callbacks.empty())
                            return;
                        JSValue nodeObj = JS_DupValue(context, targetNode->self);
                        JS_SetPropertyStr(context, object, "currentTarget", JS_DupValue(context, nodeObj));
                        JS_SetPropertyStr(context, object, "eventPhase", JS_NewInt32(context, domPhase));
                        InvokeListening(page, nodeObj, listeners, object, data);
                        JS_FreeValue(context, nodeObj);
                    };

                    if (phase == Rml::EventPhase::Capture)
                    {
                        for (size_t i = 0; i + 1 < descendants.size(); i++)
                        {
                            if (page.off || page.destroyed || Expired(page) || data->propagationStopped || data->stopped)
                                break;
                            dispatchNode(descendants[i].get(), true, 1);
                        }

                        if (!descendants.empty() && !page.off && !page.destroyed && !Expired(page) && !data->propagationStopped && !data->stopped)
                        {
                            Rml::Element* targetEl = descendants.back().get();
                            dispatchNode(targetEl, true, 2);
                            if (!page.off && !page.destroyed && !Expired(page) && !data->stopped)
                                dispatchNode(targetEl, false, 2);
                        }

                        if (bubbles)
                        {
                            for (size_t i = descendants.empty() ? 0 : descendants.size() - 1; i-- > 0;)
                            {
                                if (page.off || page.destroyed || Expired(page) || data->propagationStopped || data->stopped)
                                    break;
                                dispatchNode(descendants[i].get(), false, 3);
                            }

                            if (!descendants.empty() && !page.off && !page.destroyed && !Expired(page) && !data->propagationStopped && !data->stopped)
                                dispatchNode(mine->element.get(), false, 3);
                            for (const auto& obs : ancestors)
                            {
                                if (page.off || page.destroyed || Expired(page) || data->propagationStopped || data->stopped)
                                    break;
                                dispatchNode(obs.get(), false, 3);
                            }
                        }
                    }
                    else if (phase == Rml::EventPhase::Target)
                    {
                        bool otherCapture = !isCapture;
                        if ((otherCapture ? !data->targetCapRan : !data->targetBubRan) && !page.off && !page.destroyed && !Expired(page) && !data->stopped)
                        {
                            if (otherCapture)
                                data->targetCapRan = true;
                            else
                                data->targetBubRan = true;
                            dispatchNode(mine->element.get(), otherCapture, 2);
                        }

                        if (bubbles)
                        {
                            for (const auto& obs : ancestors)
                            {
                                if (page.off || page.destroyed || Expired(page) || data->propagationStopped || data->stopped)
                                    break;
                                dispatchNode(obs.get(), false, 3);
                            }
                        }
                    }
                    else if (phase == Rml::EventPhase::Bubble && bubbles)
                    {
                        for (const auto& obs : ancestors)
                        {
                            if (page.off || page.destroyed || Expired(page) || data->propagationStopped || data->stopped)
                                break;
                            dispatchNode(obs.get(), false, 3);
                        }
                    }
                }

                // Re-lookup by serial because JS handlers may have triggered nested clicks and reallocated g_clickToggles.
                if (pending = PendingClickOf(serial); pending != nullptr && !pending->finished)
                {
                    pending->finished = true;
                    Rml::ObserverPtr<Rml::Element> targetObs = pending->target;
                    Rml::ObserverPtr<Rml::Element> prevRadioObs = pending->prevRadio;
                    bool wasRadio = pending->isRadio;
                    bool oldChecked = pending->oldChecked;
                    bool newChecked = pending->newChecked;
                    bool wroteChecked = pending->wroteChecked;

                    if (!page.off && !page.destroyed && page.alive)
                    {
                        if (data->prevented)
                        {
                            if (Rml::Element* targetEl = targetObs.get(); targetEl != nullptr && targetEl->HasAttribute("checked") != oldChecked)
                            {
                                SuppressChange suppress(page, targetEl, wasRadio ? prevRadioObs.get() : nullptr);
                                if (oldChecked)
                                    targetEl->SetAttribute("checked", Rml::String());
                                else
                                    targetEl->RemoveAttribute("checked");
                            }

                            if (wasRadio)
                            {
                                if (Rml::Element* prev = prevRadioObs.get(); prev != nullptr && !prev->HasAttribute("checked"))
                                {
                                    SuppressChange suppress(page, prev, targetObs.get());
                                    prev->SetAttribute("checked", Rml::String());
                                }
                            }
                        }
                        else
                        {
                            if (!wroteChecked)
                            {
                                if (Rml::Element* targetEl = targetObs.get(); targetEl != nullptr && targetEl->HasAttribute("checked") != newChecked)
                                {
                                    SuppressChange suppress(page, targetEl, wasRadio ? FindCheckedRadio(page, targetEl) : nullptr);
                                    if (newChecked)
                                        targetEl->SetAttribute("checked", Rml::String());
                                    else
                                        targetEl->RemoveAttribute("checked");
                                }
                            }

                            if (Rml::Element* liveTarget = targetObs.get(); liveTarget != nullptr && liveTarget->HasAttribute("checked") != oldChecked)
                            {
                                if (page.syntheticCounts[kSynInput] > 0)
                                    DispatchSynthetic(page, liveTarget, "input", true, false, nullptr, 0, 0, 0, false, false, false, false);
                                if (!page.off && !page.destroyed && page.alive && targetObs.get() != nullptr && page.syntheticCounts[kSynChange] > 0)
                                    DispatchSynthetic(page, targetObs.get(), "change", true, false, nullptr, 0, 0, 0, false, false, false, false);
                            }
                        }
                    }
                }
            }

            JS_SetPropertyStr(context, object, "currentTarget", prevCurrent);
            JS_SetPropertyStr(context, object, "type", prevType);
            JS_SetPropertyStr(context, object, "eventPhase", prevPhase);
            data->event = prevEvent;
            data->bubbles = prevBubbles;
            data->cancelable = prevCancelable;
            data->dispatching = prevDispatching;
            data->propagationStopped = prevPropStopped;
            data->stopped = prevStopped;
        }

        JS_FreeValue(context, object);
        JS_FreeValue(context, current);
    }

    void RmlListener::OnDetach(Rml::Element*)
    {
        if (listening != nullptr)
            listening->rml = nullptr;
        delete this;
    }

    void SyntheticListener::ProcessEvent(Rml::Event& event)
    {
        if (page == nullptr || page->off || page->destroyed || !page->alive || !IsContextAlive(page->document->GetContext()))
            return;
        if (event.GetPhase() == Rml::EventPhase::Bubble)
            return;
        Page& p = *page;
        Rml::Element* target = NormalizeTarget(p, event.GetTargetElement());
        if (target == nullptr)
            return;
        const Rml::String& type = event.GetType();
        if (type == "mouseover")
        {
            if (p.syntheticCounts[kSynEnter] == 0 && p.syntheticCounts[kSynLeave] == 0)
                return;
            p.entered.erase(std::remove_if(p.entered.begin(), p.entered.end(), [](const Rml::ObserverPtr<Rml::Element>& o) { return !o; }), p.entered.end());
            std::vector<Rml::ObserverPtr<Rml::Element>> toLeave;
            p.entered.erase(std::remove_if(p.entered.begin(), p.entered.end(), [&](const Rml::ObserverPtr<Rml::Element>& o) {
                Rml::Element* e = o.get();
                if (e != nullptr && !e->Contains(target))
                {
                    toLeave.push_back(o);
                    return true;
                }
                return false;
            }), p.entered.end());
            auto isEntered = [&](Rml::Element* el) {
                for (const auto& o : p.entered)
                    if (o.get() == el)
                        return true;
                return false;
            };
            std::vector<Rml::ObserverPtr<Rml::Element>> toEnter;
            for (Rml::Element* e = target; e != nullptr && !IsContextRoot(e); e = ParentOf(e))
            {
                if (!isEntered(e))
                    toEnter.push_back(e->GetObserverPtr());
                if (e == p.document)
                    break;
            }
            std::reverse(toLeave.begin(), toLeave.end());
            std::reverse(toEnter.begin(), toEnter.end());
            for (const auto& o : toEnter)
                p.entered.push_back(o);
            Rml::Element* leftLeaf = !toLeave.empty() ? toLeave.front().get() : nullptr;
            Rml::ObserverPtr<Rml::Element> leftLeafObs = leftLeaf != nullptr ? leftLeaf->GetObserverPtr() : Rml::ObserverPtr<Rml::Element>{};
            Rml::ObserverPtr<Rml::Element> targetObs = target->GetObserverPtr();
            double mx = event.GetParameter("mouse_x", 0.0), my = event.GetParameter("mouse_y", 0.0);
            bool ctrl = event.GetParameter("ctrl_key", 0) != 0, shift = event.GetParameter("shift_key", 0) != 0;
            bool alt = event.GetParameter("alt_key", 0) != 0, meta = event.GetParameter("meta_key", 0) != 0;
            if (toLeave.empty() && toEnter.empty())
                return;
            // Hold an Entry across the leave + enter sequence so a handler closing the document cannot delete `page` mid-loop.
            Entry entry(p);
            if (!entry)
                return;
            if (p.syntheticCounts[kSynLeave] > 0)
                for (const auto& o : toLeave)
                    if (Rml::Element* e = o.get(); e != nullptr && !p.off && !p.destroyed)
                        DispatchSynthetic(p, e, "mouseleave", false, false, targetObs.get(), 0, mx, my, ctrl, shift, alt, meta);
            if (p.syntheticCounts[kSynEnter] > 0)
                for (const auto& o : toEnter)
                    if (Rml::Element* e = o.get(); e != nullptr && !p.off && !p.destroyed)
                        DispatchSynthetic(p, e, "mouseenter", false, false, leftLeafObs.get(), 0, mx, my, ctrl, shift, alt, meta);
        }
        else if (type == "mouseout")
        {
            if (p.heldRange)
            {
                const Rml::String& rawTag = event.GetTargetElement()->GetTagName();
                if (rawTag == "sliderarrowdec" || rawTag == "sliderarrowinc")
                    p.heldRange.reset();
            }

            if (p.syntheticCounts[kSynEnter] == 0 && p.syntheticCounts[kSynLeave] == 0)
                return;
            p.entered.erase(std::remove_if(p.entered.begin(), p.entered.end(), [](const Rml::ObserverPtr<Rml::Element>& o) { return !o; }), p.entered.end());
            bool removed = false;
            p.entered.erase(std::remove_if(p.entered.begin(), p.entered.end(), [&](const Rml::ObserverPtr<Rml::Element>& o) {
                if (o.get() == target)
                {
                    removed = true;
                    return true;
                }
                return false;
            }), p.entered.end());
            if (removed && p.syntheticCounts[kSynLeave] > 0)
            {
                Rml::Element* next = nullptr;
                if (Rml::Context* ctx = p.document->GetContext())
                    if (Rml::Element* h = NormalizeTarget(p, ctx->GetHoverElement()); h != nullptr && h != target)
                        next = h;
                DispatchSynthetic(p, target, "mouseleave", false, false, next, 0,
                    event.GetParameter("mouse_x", 0.0), event.GetParameter("mouse_y", 0.0),
                    event.GetParameter("ctrl_key", 0) != 0, event.GetParameter("shift_key", 0) != 0,
                    event.GetParameter("alt_key", 0) != 0, event.GetParameter("meta_key", 0) != 0);
            }
        }
        else if (type == "mousedown")
        {
            int button = event.GetParameter("button", -1);
            if (button == 0 && IsRangeInput(target))
            {
                const Rml::String& rawTag = event.GetTargetElement()->GetTagName();
                if (rawTag == "slidertrack" || rawTag == "sliderprogress" || rawTag == "sliderarrowdec" || rawTag == "sliderarrowinc")
                    PushUserInput(event, target);
                if (rawTag == "sliderarrowdec" || rawTag == "sliderarrowinc")
                    p.heldRange = target->GetObserverPtr();
            }

            if (p.syntheticCounts[kSynContextMenu] > 0 && button == 1)
            {
                if (DispatchSynthetic(p, target, "contextmenu", true, true, nullptr, 2,
                    event.GetParameter("mouse_x", 0.0), event.GetParameter("mouse_y", 0.0),
                    event.GetParameter("ctrl_key", 0) != 0, event.GetParameter("shift_key", 0) != 0,
                    event.GetParameter("alt_key", 0) != 0, event.GetParameter("meta_key", 0) != 0))
                    event.StopPropagation();
            }
        }
        else if (type == "mouseup")
        {
            if (p.heldRange && event.GetParameter("button", -1) == 0)
                p.heldRange.reset();
        }
        else if (type == "click")
        {
            if (rmlui_dynamic_cast<Rml::ElementFormControlInput*>(target) != nullptr)
            {
                PushUserInput(event, target);
                bool isRadio = false;
                if (IsCheckableInput(target, isRadio) && !static_cast<Rml::ElementFormControl*>(target)->IsDisabled())
                {
                    if (auto* numbered = dynamic_cast<const NumberedEvent*>(&event))
                    {
                        bool oldChecked = target->HasAttribute("checked");
                        bool newChecked = isRadio ? true : !oldChecked;
                        Rml::ObserverPtr<Rml::Element> prevRadio;
                        if (isRadio && !oldChecked)
                            if (Rml::Element* prev = FindCheckedRadio(p, target))
                                prevRadio = prev->GetObserverPtr();
                        g_clickToggles.push_back({ numbered->serial, &p, target->GetObserverPtr(), prevRadio, isRadio, oldChecked, newChecked, false, false, false });
                    }
                }
            }
            else
            {
                for (Rml::Element* e = target; e != nullptr && e != p.document; e = ParentOf(e))
                {
                    if (e->GetTagName() == "option")
                    {
                        if (Rml::Element* parent = ParentOf(e); parent != nullptr && rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(parent) != nullptr)
                            PushUserInput(event, parent);
                        break;
                    }
                }
            }
        }
        else if (type == "drag")
        {
            if (IsRangeInput(target))
            {
                const Rml::String& rawTag = event.GetTargetElement()->GetTagName();
                if (rawTag == "sliderbar" || rawTag == "slidertrack" || rawTag == "sliderprogress")
                    PushUserInput(event, target);
            }
        }
        else if (type == "keydown")
        {
            using namespace Rml::Input;
            int key = event.GetParameter<int>("key_identifier", 0);
            if (rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(target) != nullptr)
            {
                if (key == KI_UP || key == KI_DOWN)
                    PushUserInput(event, target);
            }
            else if (IsRangeInput(target))
            {
                if (key == KI_LEFT || key == KI_RIGHT || key == KI_UP || key == KI_DOWN)
                    PushUserInput(event, target);
            }
            else if (IsTextEntryControl(target))
            {
                bool ctrl = event.GetParameter<int>("ctrl_key", 0) > 0;
                bool numlock = event.GetParameter<int>("num_lock_key", 0) > 0;
                if (key == KI_BACK || key == KI_DELETE || key == KI_RETURN || key == KI_NUMPADENTER
                    || (key == KI_DECIMAL && !numlock) || (ctrl && (key == KI_X || key == KI_V)))
                    PushUserInput(event, target);
            }
        }
        else if (type == "textinput")
        {
            if (IsTextEntryControl(target)
                && event.GetParameter<int>("ctrl_key", 0) == 0
                && event.GetParameter<int>("alt_key", 0) == 0
                && event.GetParameter<int>("meta_key", 0) == 0)
                PushUserInput(event, target);
        }
        else if (type == "focus")
        {
            Rml::Element* prev = p.lastFocused.get();
            if (prev == target)
                prev = nullptr;
            p.lastFocused = target->GetObserverPtr();
            if (IsTextEntryControl(target))
            {
                p.focusedControl = target->GetObserverPtr();
                p.focusedValue = static_cast<Rml::ElementFormControl*>(target)->GetValue();
            }

            if (p.syntheticCounts[kSynFocusIn] > 0)
                DispatchSynthetic(p, target, "focusin", true, false, prev, 0, 0, 0, false, false, false, false);
        }
        else if (type == "blur")
        {
            Rml::Element* next = nullptr;
            if (Rml::Context* ctx = p.document->GetContext())
                if (Rml::Element* f = NormalizeTarget(p, ctx->GetFocusElement()); f != nullptr && f != target)
                    next = f;
            Rml::ObserverPtr<Rml::Element> targetObs = target->GetObserverPtr();
            Rml::ObserverPtr<Rml::Element> nextObs = next != nullptr ? next->GetObserverPtr() : Rml::ObserverPtr<Rml::Element>{};
            bool fireChange = false;
            if (p.focusedControl.get() == target)
            {
                auto* control = static_cast<Rml::ElementFormControl*>(target);
                std::string cur = control->GetValue();
                std::string prevVal = std::move(p.focusedValue);
                p.focusedControl.reset();
                p.focusedValue.clear();
                fireChange = cur != prevVal && p.syntheticCounts[kSynChange] > 0;
            }

            bool fireFocusOut = p.syntheticCounts[kSynFocusOut] > 0;
            if (p.heldRange.get() == targetObs.get())
                p.heldRange.reset();
            if (p.lastFocused.get() == targetObs.get())
                p.lastFocused.reset();
            if (!fireChange && !fireFocusOut)
                return;
            Entry entry(p);
            if (!entry)
                return;
            if (fireChange && targetObs.get() != nullptr && !p.off && !p.destroyed)
                DispatchSynthetic(p, targetObs.get(), "change", true, false, nullptr, 0, 0, 0, false, false, false, false);
            if (fireFocusOut && targetObs.get() != nullptr && !p.off && !p.destroyed)
                DispatchSynthetic(p, targetObs.get(), "focusout", true, false, nextObs.get(), 0, 0, 0, false, false, false, false);
        }
        else if (type == "change")
        {
            if (IsChangeSuppressed(p, event) || !IsUserChange(p, event))
                return;
            bool isTextEntry = IsTextEntryControl(target);
            bool isTextArea = rmlui_dynamic_cast<Rml::ElementFormControlTextArea*>(target) != nullptr;
            bool linebreak = event.GetParameter("linebreak", false);
            bool fireInput = p.syntheticCounts[kSynInput] > 0;
            bool fireChange = p.syntheticCounts[kSynChange] > 0 && (!isTextEntry || (!isTextArea && linebreak));
            if (!fireInput && !fireChange)
                return;
            if (isTextEntry && !isTextArea && linebreak && p.focusedControl.get() == target)
                p.focusedValue = static_cast<Rml::ElementFormControl*>(target)->GetValue();
            Rml::ObserverPtr<Rml::Element> targetObs = target->GetObserverPtr();
            Entry entry(p);
            if (!entry)
                return;
            if (fireInput && targetObs.get() != nullptr && !p.off && !p.destroyed)
                DispatchSynthetic(p, targetObs.get(), "input", true, false, nullptr, 0, 0, 0, false, false, false, false);
            if (fireChange && targetObs.get() != nullptr && !p.off && !p.destroyed)
                DispatchSynthetic(p, targetObs.get(), "change", true, false, nullptr, 0, 0, 0, false, false, false, false);
        }
    }

    void SyntheticListener::OnDetach(Rml::Element*)
    {
        if (page != nullptr)
        {
            page->synthetic.erase(std::remove_if(page->synthetic.begin(), page->synthetic.end(),
                [this](const std::pair<std::string, SyntheticListener*>& entry) { return entry.second == this; }), page->synthetic.end());
        }

        delete this;
    }

    // ---- The document ----

    JSValue QueryOne(JSContext* context, Page& page, Rml::Element* from, const std::string& selector)
    {
        return Wrap(page, from->QuerySelector(selector));
    }

    JSValue QueryAll(JSContext* context, Page& page, Rml::Element* from, const std::string& selector, bool withRoot)
    {
        Rml::ElementList list;
        if (withRoot && from->Matches(selector))
            list.push_back(from);
        from->QuerySelectorAll(list, selector);
        JSValue array = JS_NewArray(context);
        uint32_t index = 0;
        for (Rml::Element* element : list)
        {
            if (JS_IsException(array))
                break;
            if (IsPartOfControl(element))
                continue;
            JSValue node = Wrap(page, element);
            if (JS_IsException(node) || JS_SetPropertyUint32(context, array, index++, node) < 0)
            {
                JS_FreeValue(context, array);
                return JS_EXCEPTION;
            }
        }

        return array;
    }

    JSValue ElementQuery(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv, int all)
    {
        SELF();
        std::string selector;
        if (!StringOf(context, ARGUMENT(0), selector, kMaxSelector))
            return JS_EXCEPTION;
        STILL();
        return all != 0 ? QueryAll(context, *self.page, self.element, selector, false) : QueryOne(context, *self.page, self.element, selector);
    }

    enum DocumentMethod { kById, kQuery, kQueryAll, kCreateElement, kCreateElementNs, kCreateText, kCreateComment, kCreateFragment, kCreateEvent, kListen, kUnlisten, kDispatch, kContains };

    JSValue CallDocument(JSContext* context, JSValueConst, int argc, JSValueConst* argv, int which)
    {
        Page& page = *PageOf(context);
        if (Expired(page))
            return ThrowInterrupted(context);
        Rml::ElementDocument* document = page.document;
        if (which == kListen || which == kUnlisten || which == kDispatch || which == kContains)
        {
            JSValue body = Wrap(page, document);
            JSValue result;
            if (which == kDispatch)
                result = DispatchEvent(context, body, argc, argv);
            else if (which == kContains)
                result = (argc > 0 && Same(argv[0], page.documentObject)) ? JS_TRUE : Contains(context, body, argc, argv);
            else
            {
                Self self(context, body);
                result = self ? ListenOn(context, self, argc, argv, which == kListen) : JS_EXCEPTION;
            }

            JS_FreeValue(context, body);
            return result;
        }

        if (which == kCreateFragment)
        {
            if (!Charge(page, 1))
                return JS_EXCEPTION;
            Rml::ElementPtr made = document->CreateElement("div");
            return Adopt(page, std::move(made), true);
        }

        if (which == kCreateEvent)
            return CreateEvent(context, page, argc, argv);

        std::string text;
        JSValueConst first = ARGUMENT(which == kCreateElementNs ? 1 : 0);
        if (!StringOf(context, first, text, which == kQuery || which == kQueryAll ? kMaxSelector : kMaxText))
            return JS_EXCEPTION;
        switch (which)
        {
        case kById: return Wrap(page, FindById(document, text));
        case kQuery: return document->Matches(text) ? Wrap(page, document) : QueryOne(context, page, document, text);
        case kQueryAll: return QueryAll(context, page, document, text, true);
        case kCreateElement:
        case kCreateElementNs:
        {
            text = Lower(text);
            bool name = !text.empty() && text.size() <= 64 && text[0] >= 'a' && text[0] <= 'z';
            for (char c : text)
                name = name && ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '-' || c == '_');
            if (!name || text == "body" || text == "html" || text == "head")
                return JS_ThrowTypeError(context, "not an element that a script can make");
            if (!Charge(page, 1))
                return JS_EXCEPTION;
            Rml::ElementPtr made = document->CreateElement(text);
            if (made && rmlui_dynamic_cast<Rml::ElementDocument*>(made.get()) != nullptr)
                return JS_ThrowTypeError(context, "not an element that a script can make");
            return Adopt(page, std::move(made));
        }
        default:
        {
            if (!Charge(page, 1 + ByteUnits(text.size())))
                return JS_EXCEPTION;
            Rml::ElementPtr made = document->CreateTextNode("");
            auto* element = rmlui_dynamic_cast<Rml::ElementText*>(made.get());
            if (element != nullptr && which == kCreateText)
                element->SetText(text);
            JSValue object = Adopt(page, std::move(made), false, which == kCreateComment);
            if (which == kCreateComment && !JS_IsException(object))
            {
                auto* node = static_cast<NodeData*>(JS_GetOpaque(object, g_nodeClass));
                node->comment = true;
                node->data = std::move(text);
            }

            return object;
        }
        }
    }

    enum DocumentProperty { kBody, kHead, kDocumentNodeType, kDocumentNodeName, kChildNodes, kActiveElement, kDocumentNull, kDocumentUndefined, kDocumentConnected };

    JSValue SetDocumentNoop(JSContext*, JSValueConst, JSValueConst, int) { return JS_UNDEFINED; }

    JSValue GetDocument(JSContext* context, JSValueConst, int which)
    {
        Page& page = *PageOf(context);
        if (Expired(page))
            return ThrowInterrupted(context);
        switch (which)
        {
        case kBody: return Wrap(page, page.document);
        case kHead:
        case kDocumentNull: return JS_NULL;
        case kDocumentUndefined: return JS_UNDEFINED;
        case kDocumentConnected: return JS_NewBool(context, page.alive && page.document->GetParentNode() != nullptr);
        case kDocumentNodeType: return JS_NewInt32(context, 9);
        case kDocumentNodeName: return JS_NewString(context, "#document");
        case kChildNodes:
        {
            JSValue array = JS_NewArray(context);
            if (!JS_IsException(array))
                JS_SetPropertyUint32(context, array, 0, Wrap(page, page.document));
            return array;
        }
        default:
        {
            Rml::Context* rml = page.document->GetContext();
            Rml::Element* focused = rml != nullptr ? PublicNode(rml->GetFocusElement()) : nullptr;
            return Wrap(page, focused != nullptr && focused->GetOwnerDocument() == page.document ? focused : page.document);
        }
        }
    }

    // ---- Timers ----

    enum TimerKind { kTimeout, kInterval, kFrame };

    JSValue SetTimer(JSContext* context, JSValueConst, int argc, JSValueConst* argv, int kind)
    {
        Page& page = *PageOf(context);
        if (Expired(page))
            return ThrowInterrupted(context);
        if (!JS_IsFunction(context, ARGUMENT(0)))
            return JS_ThrowTypeError(context, "a timer takes a function");
        double delay = 0;
        if (kind != kFrame && argc > 1 && JS_ToFloat64(context, &delay, argv[1]) < 0)
            return JS_EXCEPTION;
        if (page.timers.size() >= kMaxTimers)
            return JS_ThrowRangeError(context, "the page has too many timers");
        delay = std::isfinite(delay) ? std::max(delay, 0.0) : 0.0;
        Timer timer;
        timer.due = GameSeconds() + delay / 1000.0;
        timer.interval = kind == kInterval ? delay : -1;
        timer.frame = kind == kFrame;
        timer.function = JS_DupValue(context, argv[0]);
        for (int i = 2; kind != kFrame && i < std::min(argc, 10); i++)
            timer.arguments.push_back(JS_DupValue(context, argv[i]));
        uint32_t id = page.nextTimer++;
        page.timers.emplace(id, std::move(timer));
        return JS_NewInt32(context, (int32_t)id);
    }

    void FreeTimer(Page& page, Timer& timer)
    {
        JS_FreeValue(page.context, timer.function);
        for (JSValue argument : timer.arguments)
            JS_FreeValue(page.context, argument);
    }

    void RemoveTimer(Page& page, uint32_t id)
    {
        auto found = page.timers.find(id);
        if (found == page.timers.end())
            return;
        Timer timer = std::move(found->second);
        page.timers.erase(found);
        FreeTimer(page, timer);
    }

    JSValue ClearTimer(JSContext* context, JSValueConst, int argc, JSValueConst* argv)
    {
        double id = 0;
        if (JS_ToFloat64(context, &id, ARGUMENT(0)) < 0)
            return JS_EXCEPTION;
        if (id >= 1 && id < 4294967296.0)
            RemoveTimer(*PageOf(context), (uint32_t)id);
        return JS_UNDEFINED;
    }

    void RunTimers(Page& page)
    {
        Pin pin(page);
        double now = GameSeconds();
        std::vector<std::pair<double, uint32_t>> due;
        for (const auto& [id, timer] : page.timers)
            if (timer.frame || timer.due <= now + 1e-9)
                due.emplace_back(timer.due, id); // an animation frame is due from when it was asked for
        std::sort(due.begin(), due.end());

        for (const auto& [when, id] : due)
        {
            if (page.off || page.destroyed || !page.alive || page.document->GetParentNode() == nullptr || !HasTimeInFrame(page))
                break;
            auto found = page.timers.find(id);
            if (found == page.timers.end())
                continue;
            Share share(page); // declared first: it counts what ends with the entry too
            Entry entry(page);
            if (!entry)
                break;
            JSContext* context = page.context;
            Timer& timer = found->second;
            bool frame = timer.frame;
            JSValue function = JS_DupValue(context, timer.function);
            std::vector<JSValue> arguments;
            for (JSValue argument : timer.arguments)
                arguments.push_back(JS_DupValue(context, argument));
            if (timer.interval >= 0)
                timer.due = now + std::max(timer.interval, 1.0) / 1000.0;
            else
                RemoveTimer(page, id);
            if (frame)
                arguments.push_back(JS_NewFloat64(context, now * 1000.0));
            JSValue result = JS_Call(context, function, JS_UNDEFINED, (int)arguments.size(), arguments.data());
            if (JS_IsException(result))
                ReportException(page);
            JS_FreeValue(context, result);
            JS_FreeValue(context, function);
            for (JSValue argument : arguments)
                JS_FreeValue(context, argument);
        }
    }

    // ---- console and game ----

    JSValue Console(JSContext* context, JSValueConst, int argc, JSValueConst* argv, int type)
    {
        Page& page = *PageOf(context);
        if (Expired(page))
            return ThrowInterrupted(context);
        if (page.consoleLeft <= 0)
            return JS_UNDEFINED;
        std::string line;
        for (int i = 0; i < argc && line.size() < 4000; i++)
        {
            size_t length = 0;
            const char* text = JS_ToCStringLen(context, &length, argv[i]);
            if (text == nullptr)
                return JS_EXCEPTION;
            line += (i > 0 ? " " : "") + std::string(text, std::min<size_t>(length, 2000));
            JS_FreeCString(context, text);
        }

        page.consoleLeft--;
        Rml::Log::Message((Rml::Log::Type)type, "%s: %s", page.url.c_str(), line.c_str());
        return JS_UNDEFINED;
    }

    int JsonDepth(const std::string& json)
    {
        int depth = 0, deepest = 0;
        bool inString = false;
        for (size_t i = 0; i < json.size(); i++)
        {
            char c = json[i];
            if (inString)
            {
                if (c == '\\')
                    i++;
                else
                    inString = c != '"';
            }
            else if (c == '"')
                inString = true;
            else if (c == '[' || c == '{')
                deepest = std::max(deepest, ++depth);
            else if (c == ']' || c == '}')
                depth--;
        }

        return deepest;
    }

    JSValue PostToHost(JSContext* context, JSValueConst, int argc, JSValueConst* argv)
    {
        Page& page = *PageOf(context);
        if (Expired(page))
            return ThrowInterrupted(context);
        STRING(name, ARGUMENT(0));
        JSValue encoded = JS_JSONStringify(context, ARGUMENT(1), JS_UNDEFINED, JS_UNDEFINED);
        if (JS_IsException(encoded))
            return encoded;
        // What JSON leaves out (a function, a symbol) is refused, not sent as nothing.
        if (JS_IsUndefined(encoded) && !JS_IsUndefined(ARGUMENT(1)))
            return JS_ThrowTypeError(context, "the value cannot be posted");
        std::string json = "null";
        if (!JS_IsUndefined(encoded) && !StringOf(context, encoded, json))
        {
            JS_FreeValue(context, encoded);
            return JS_EXCEPTION;
        }

        JS_FreeValue(context, encoded);
        if (JsonDepth(json) > kMaxJsonDepth)
            return JS_ThrowRangeError(context, "the value is nested too deep to post");
        Rml::Dictionary parameters;
        parameters["name"] = Rml::String(name);
        parameters["json"] = Rml::String(json);
        // The host's handlers have their own limits: their time is not the page's.
        double before = Now();
        page.document->DispatchEvent("weftpost", parameters);
        if (page.destroyed || !page.alive)
            return ThrowInterrupted(context);
        double spent = Now() - before;
        page.deadline += spent;
        g_hostTime += spent;
        return JS_UNDEFINED;
    }

    JSValue OnPost(JSContext* context, JSValueConst, int argc, JSValueConst* argv)
    {
        Page& page = *PageOf(context);
        STRING(name, ARGUMENT(0));
        auto found = page.posted.find(name);
        if (found != page.posted.end())
        {
            JS_FreeValue(context, found->second);
            page.posted.erase(found);
        }

        if (JS_IsFunction(context, ARGUMENT(1)))
        {
            if (page.posted.size() >= 256)
                return JS_ThrowRangeError(context, "the page has too many handlers");
            page.posted.emplace(std::move(name), JS_DupValue(context, argv[1]));
        }

        return JS_UNDEFINED;
    }

    // ---- Setting up a runtime ----

    void Define(JSContext* context, JSValueConst object, const char* name, Function function, int length)
    {
        JS_DefinePropertyValueStr(context, object, name, JS_NewCFunction(context, function, name, length), JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE);
    }

    void DefineMagic(JSContext* context, JSValueConst object, const char* name, JSCFunctionMagic* function, int length, int magic)
    {
        JSValue made = JS_NewCFunctionMagic(context, function, name, length, JS_CFUNC_generic_magic, magic);
        JS_DefinePropertyValueStr(context, object, name, made, JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE);
    }

    using Getter = JSValue(JSContext*, JSValueConst, int);
    using Setter = JSValue(JSContext*, JSValueConst, JSValueConst, int);

    void DefineProperty(JSContext* context, JSValueConst object, const char* name, Getter* get, Setter* set, int magic)
    {
        JSCFunctionType type;
        type.getter_magic = get;
        JSValue getter = JS_NewCFunction2(context, type.generic, name, 0, JS_CFUNC_getter_magic, magic);
        JSValue setter = JS_UNDEFINED;
        if (set != nullptr)
        {
            type.setter_magic = set;
            setter = JS_NewCFunction2(context, type.generic, name, 1, JS_CFUNC_setter_magic, magic);
        }

        JSAtom atom = JS_NewAtom(context, name);
        JS_DefinePropertyGetSet(context, object, atom, getter, setter, JS_PROP_CONFIGURABLE | JS_PROP_ENUMERABLE);
        JS_FreeAtom(context, atom);
    }

    bool SetUpClasses(Page& page)
    {
        JSRuntime* runtime = page.runtime;
        static JSClassDef node = { "Node", NodeFinalizer, NodeMark, nullptr, nullptr };
        static JSClassDef group = { "NodeGroup", GroupFinalizer, GroupMark, nullptr, nullptr };
        static JSClassDef event = { "Event", EventFinalizer, nullptr, nullptr, nullptr };
        static JSClassDef style = { "CSSStyleDeclaration", HeldFinalizer, HeldMark, nullptr, &g_styleExotic };
        static JSClassDef computedStyle = { "CSSStyleDeclaration", HeldFinalizer, HeldMark, nullptr, &g_computedStyleExotic };
        static JSClassDef classList = { "DOMTokenList", HeldFinalizer, HeldMark, nullptr, nullptr };
        static JSClassDef dataset = { "DOMStringMap", HeldFinalizer, HeldMark, nullptr, &g_datasetExotic };
        static JSClassDef abortController = { "AbortController", AbortControllerFinalizer, AbortControllerMark, nullptr, nullptr };
        static JSClassDef abortSignal = { "AbortSignal", AbortSignalFinalizer, AbortSignalMark, nullptr, nullptr };
        const std::pair<JSClassID*, const JSClassDef*> classes[] = { { &g_nodeClass, &node }, { &g_groupClass, &group }, { &g_eventClass, &event },
            { &g_styleClass, &style }, { &g_computedStyleClass, &computedStyle }, { &g_classListClass, &classList }, { &g_datasetClass, &dataset },
            { &g_abortControllerClass, &abortController }, { &g_abortSignalClass, &abortSignal } };
        for (const auto& [id, definition] : classes)
        {
            JS_NewClassID(runtime, id);
            if (JS_NewClass(runtime, *id, definition) < 0)
                return false;
        }

        return true;
    }

    void SetUpGlobals(Page& page)
    {
        JSContext* context = page.context;

        // Node's prototype; that of elements, which inherits it, hangs on it as `element`.
        JSValue node = JS_NewObject(context);
        const std::pair<const char*, int> relatives[] = { { "parentNode", kParent }, { "parentElement", kParentElement },
            { "firstChild", kFirst }, { "lastChild", kLast }, { "nextSibling", kNext }, { "previousSibling", kPrevious } };
        for (const auto& [name, which] : relatives)
            DefineProperty(context, node, name, GetRelative, nullptr, which);
        DefineProperty(context, node, "childNodes", GetChildren, nullptr, 0);
        DefineProperty(context, node, "nodeType", GetNode, nullptr, kNodeType);
        DefineProperty(context, node, "nodeName", GetNode, nullptr, kNodeName);
        DefineProperty(context, node, "nodeValue", GetNode, SetNode, kNodeValue);
        DefineProperty(context, node, "data", GetNode, SetNode, kData);
        DefineProperty(context, node, "textContent", GetNode, SetNode, kTextContent);
        DefineProperty(context, node, "isConnected", GetNode, nullptr, kIsConnected);
        DefineProperty(context, node, "ownerDocument", GetNode, nullptr, kOwnerDocument);
        static const JSCFunctionListEntry kNodeMethods[] = {
            JS_CFUNC_DEF("appendChild", 1, AppendChild),
            JS_CFUNC_DEF("insertBefore", 2, InsertBefore),
            JS_CFUNC_DEF("removeChild", 1, RemoveChild),
            JS_CFUNC_DEF("replaceChild", 2, ReplaceChild),
            JS_CFUNC_DEF("remove", 0, Remove),
            JS_CFUNC_MAGIC_DEF("before", 0, EditAtSelf, kBefore),
            JS_CFUNC_MAGIC_DEF("after", 0, EditAtSelf, kAfter),
            JS_CFUNC_MAGIC_DEF("replaceWith", 0, EditAtSelf, kReplaceWith),
            JS_CFUNC_DEF("cloneNode", 1, CloneNode),
            JS_CFUNC_DEF("contains", 1, Contains),
            JS_CFUNC_DEF("addEventListener", 2, AddEventListener),
            JS_CFUNC_DEF("removeEventListener", 2, RemoveEventListener),
            JS_CFUNC_DEF("dispatchEvent", 1, DispatchEvent),
        };
        JS_SetPropertyFunctionList(context, node, kNodeMethods, sizeof(kNodeMethods) / sizeof(kNodeMethods[0]));

        JSValue fragment = JS_NewObjectProto(context, node);
        DefineProperty(context, fragment, "children", GetChildren, nullptr, 1);
        DefineProperty(context, fragment, "firstElementChild", GetRelative, nullptr, kFirstElement);
        DefineProperty(context, fragment, "lastElementChild", GetRelative, nullptr, kLastElement);
        DefineProperty(context, fragment, "childElementCount", GetChildElementCount, nullptr, 0);
        static const JSCFunctionListEntry kFragmentMethods[] = {
            JS_CFUNC_DEF("append", 0, AppendNodes),
            JS_CFUNC_DEF("prepend", 0, PrependNodes),
            JS_CFUNC_DEF("replaceChildren", 0, ReplaceChildren),
            JS_CFUNC_MAGIC_DEF("querySelector", 1, ElementQuery, 0),
            JS_CFUNC_MAGIC_DEF("querySelectorAll", 1, ElementQuery, 1),
        };
        JS_SetPropertyFunctionList(context, fragment, kFragmentMethods, sizeof(kFragmentMethods) / sizeof(kFragmentMethods[0]));
        page.fragmentProto = fragment;

        JSValue element = JS_NewObjectProto(context, node);
        const std::pair<const char*, int> properties[] = { { "tagName", kTagName }, { "localName", kLocalName }, { "namespaceURI", kNamespace },
            { "attributes", kAttributes }, { "options", kOptions } };
        for (const auto& [name, which] : properties)
            DefineProperty(context, element, name, GetElement, nullptr, which);
        const std::pair<const char*, int> settable[] = { { "id", kId }, { "className", kClassName }, { "type", kType }, { "value", kValue }, { "checked", kChecked },
            { "disabled", kDisabled }, { "selected", kSelected }, { "selectedIndex", kSelectedIndex }, { "innerHTML", kInnerHtml } };
        for (const auto& [name, which] : settable)
            DefineProperty(context, element, name, GetElement, SetElement, which);
        DefineProperty(context, element, "children", GetChildren, nullptr, 1);
        DefineProperty(context, element, "firstElementChild", GetRelative, nullptr, kFirstElement);
        DefineProperty(context, element, "lastElementChild", GetRelative, nullptr, kLastElement);
        DefineProperty(context, element, "nextElementSibling", GetRelative, nullptr, kNextElement);
        DefineProperty(context, element, "previousElementSibling", GetRelative, nullptr, kPreviousElement);
        DefineProperty(context, element, "childElementCount", GetChildElementCount, nullptr, 0);
        DefineProperty(context, element, "style", GetStyleObject, SetStyleObject, 0);
        DefineProperty(context, element, "classList", GetStyleObject, nullptr, 1);
        DefineProperty(context, element, "dataset", GetStyleObject, nullptr, 2);
        for (int i = 0; i < kEventCount; i++)
            DefineProperty(context, element, (std::string("on") + kEventNames[i].dom).c_str(), GetHandler, SetHandler, i);
        static const JSCFunctionListEntry kElementMethods[] = {
            JS_CFUNC_DEF("getAttribute", 1, GetAttribute),
            JS_CFUNC_DEF("setAttribute", 2, SetAttribute),
            JS_CFUNC_DEF("hasAttribute", 1, HasAttribute),
            JS_CFUNC_DEF("removeAttribute", 1, RemoveAttribute),
            JS_CFUNC_DEF("focus", 0, Focus),
            JS_CFUNC_DEF("blur", 0, Blur),
            JS_CFUNC_DEF("click", 0, Click),
            JS_CFUNC_DEF("getBoundingClientRect", 0, GetRect),
            JS_CFUNC_DEF("append", 0, AppendNodes),
            JS_CFUNC_DEF("prepend", 0, PrependNodes),
            JS_CFUNC_DEF("replaceChildren", 0, ReplaceChildren),
            JS_CFUNC_DEF("matches", 1, MatchesSelector),
            JS_CFUNC_DEF("closest", 1, ClosestSelector),
            JS_CFUNC_MAGIC_DEF("querySelector", 1, ElementQuery, 0),
            JS_CFUNC_MAGIC_DEF("querySelectorAll", 1, ElementQuery, 1),
        };
        JS_SetPropertyFunctionList(context, element, kElementMethods, sizeof(kElementMethods) / sizeof(kElementMethods[0]));
        JSValue global = JS_GetGlobalObject(context);
        auto defineInterface = [&](const char* name, JSValueConst proto) {
            JSValue ctor = JS_NewCFunction2(context, AbortSignalConstructor, name, 0, JS_CFUNC_constructor, 0);
            JS_SetConstructor(context, ctor, proto);
            JS_DefinePropertyValueStr(context, global, name, ctor, JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE);
        };

        defineInterface("Node", node);
        static const JSCFunctionListEntry kNodeTypes[] = {
            JS_PROP_INT32_DEF("ELEMENT_NODE", 1, JS_PROP_ENUMERABLE),
            JS_PROP_INT32_DEF("TEXT_NODE", 3, JS_PROP_ENUMERABLE),
            JS_PROP_INT32_DEF("COMMENT_NODE", 8, JS_PROP_ENUMERABLE),
            JS_PROP_INT32_DEF("DOCUMENT_NODE", 9, JS_PROP_ENUMERABLE),
            JS_PROP_INT32_DEF("DOCUMENT_FRAGMENT_NODE", 11, JS_PROP_ENUMERABLE),
        };
        JSValue nodeCtor = JS_GetPropertyStr(context, global, "Node");
        JS_SetPropertyFunctionList(context, node, kNodeTypes, sizeof(kNodeTypes) / sizeof(kNodeTypes[0]));
        JS_SetPropertyFunctionList(context, nodeCtor, kNodeTypes, sizeof(kNodeTypes) / sizeof(kNodeTypes[0]));
        JS_FreeValue(context, nodeCtor);

        defineInterface("DocumentFragment", fragment);
        JSValue shadowRoot = JS_NewObjectProto(context, fragment);
        defineInterface("ShadowRoot", shadowRoot);
        JS_FreeValue(context, shadowRoot);

        JSValue characterData = JS_NewObjectProto(context, node);
        defineInterface("CharacterData", characterData);
        JSValue textProto = JS_NewObjectProto(context, characterData);
        defineInterface("Text", textProto);
        page.textProto = textProto;
        JSValue commentProto = JS_NewObjectProto(context, characterData);
        defineInterface("Comment", commentProto);
        page.commentProto = commentProto;
        JS_FreeValue(context, characterData);

        defineInterface("Element", element);
        JSValue htmlElement = JS_NewObjectProto(context, element);
        defineInterface("HTMLElement", htmlElement);
        page.htmlElementProto = htmlElement;
        constexpr std::pair<const char*, const char*> kHtmlElementInterfaces[] = {
            { "div", "HTMLDivElement" }, { "span", "HTMLSpanElement" }, { "p", "HTMLParagraphElement" },
            { "a", "HTMLAnchorElement" }, { "button", "HTMLButtonElement" }, { "input", "HTMLInputElement" },
            { "textarea", "HTMLTextAreaElement" }, { "select", "HTMLSelectElement" }, { "option", "HTMLOptionElement" },
            { "form", "HTMLFormElement" }, { "label", "HTMLLabelElement" }, { "ul", "HTMLUListElement" },
            { "ol", "HTMLOListElement" }, { "li", "HTMLLIElement" }, { "img", "HTMLImageElement" },
            { "iframe", "HTMLIFrameElement" }, { "frame", "HTMLFrameElement" }, { "script", "HTMLScriptElement" },
            { "style", "HTMLStyleElement" }, { "link", "HTMLLinkElement" }, { "template", "HTMLTemplateElement" },
            { "canvas", "HTMLCanvasElement" }, { "video", "HTMLVideoElement" }, { "audio", "HTMLAudioElement" },
            { "body", "HTMLBodyElement" }, { "head", "HTMLHeadElement" }, { "html", "HTMLHtmlElement" },
            { "table", "HTMLTableElement" }, { "tr", "HTMLTableRowElement" }, { "object", "HTMLObjectElement" },
        };
        for (const auto& [tag, iface] : kHtmlElementInterfaces)
        {
            JSValue tagProto = JS_NewObjectProto(context, htmlElement);
            defineInterface(iface, tagProto);
            page.tagProtos.emplace(tag, tagProto);
        }

        JSValue svgElement = JS_NewObjectProto(context, element);
        defineInterface("SVGElement", svgElement);
        JSValue svgSvgElement = JS_NewObjectProto(context, svgElement);
        defineInterface("SVGSVGElement", svgSvgElement);
        JS_FreeValue(context, svgSvgElement);
        JS_FreeValue(context, svgElement);

        JSValue mathmlElement = JS_NewObjectProto(context, element);
        defineInterface("MathMLElement", mathmlElement);
        JS_FreeValue(context, mathmlElement);

        JS_FreeValue(context, element);
        JS_SetClassProto(context, g_nodeClass, node);

        JSValue event = JS_NewObject(context);
        static const JSCFunctionListEntry kEventMethods[] = {
            JS_CFUNC_MAGIC_DEF("preventDefault", 0, CallEvent, kPreventDefault),
            JS_CFUNC_MAGIC_DEF("stopPropagation", 0, CallEvent, kStopPropagation),
            JS_CFUNC_MAGIC_DEF("stopImmediatePropagation", 0, CallEvent, kStopImmediate),
            JS_CFUNC_MAGIC_DEF("initEvent", 1, CallEvent, kInitEvent),
        };
        JS_SetPropertyFunctionList(context, event, kEventMethods, sizeof(kEventMethods) / sizeof(kEventMethods[0]));
        DefineProperty(context, event, "defaultPrevented", GetEventFlag, nullptr, 0);
        DefineProperty(context, event, "bubbles", GetEventFlag, nullptr, 1);
        DefineProperty(context, event, "cancelable", GetEventFlag, nullptr, 2);
        DefineProperty(context, event, "composed", GetEventFlag, nullptr, 3);
        DefineProperty(context, event, "isTrusted", GetEventFlag, nullptr, 4);
        static const JSCFunctionListEntry kEventPhases[] = {
            JS_PROP_INT32_DEF("NONE", 0, JS_PROP_ENUMERABLE),
            JS_PROP_INT32_DEF("CAPTURING_PHASE", 1, JS_PROP_ENUMERABLE),
            JS_PROP_INT32_DEF("AT_TARGET", 2, JS_PROP_ENUMERABLE),
            JS_PROP_INT32_DEF("BUBBLING_PHASE", 3, JS_PROP_ENUMERABLE),
        };
        JS_SetPropertyFunctionList(context, event, kEventPhases, sizeof(kEventPhases) / sizeof(kEventPhases[0]));
        JSValue eventCtor = JS_NewCFunction2(context, EventConstructor, "Event", 1, JS_CFUNC_constructor, 0);
        JS_SetPropertyFunctionList(context, eventCtor, kEventPhases, sizeof(kEventPhases) / sizeof(kEventPhases[0]));
        JS_SetConstructor(context, eventCtor, event);
        JSValue customEvent = JS_NewObjectProto(context, event);
        JSValue customEventCtor = JS_NewCFunction2(context, CustomEventConstructor, "CustomEvent", 1, JS_CFUNC_constructor, 0);
        JS_SetConstructor(context, customEventCtor, customEvent);
        page.customEventProto = customEvent;
        JS_SetClassProto(context, g_eventClass, event);

        JSValue style = JS_NewObject(context);
        static const JSCFunctionListEntry kStyleMethods[] = {
            JS_CFUNC_MAGIC_DEF("setProperty", 2, CallStyle, kSetProperty),
            JS_CFUNC_MAGIC_DEF("removeProperty", 1, CallStyle, kRemoveProperty),
            JS_CFUNC_MAGIC_DEF("getPropertyValue", 1, CallStyle, kGetPropertyValue),
        };
        JS_SetPropertyFunctionList(context, style, kStyleMethods, sizeof(kStyleMethods) / sizeof(kStyleMethods[0]));
        JS_SetClassProto(context, g_styleClass, style);

        JSValue computedStyle = JS_NewObject(context);
        static const JSCFunctionListEntry kComputedStyleMethods[] = {
            JS_CFUNC_MAGIC_DEF("setProperty", 2, CallComputedStyle, kSetProperty),
            JS_CFUNC_MAGIC_DEF("removeProperty", 1, CallComputedStyle, kRemoveProperty),
            JS_CFUNC_MAGIC_DEF("getPropertyValue", 1, CallComputedStyle, kGetPropertyValue),
        };
        JS_SetPropertyFunctionList(context, computedStyle, kComputedStyleMethods, sizeof(kComputedStyleMethods) / sizeof(kComputedStyleMethods[0]));
        JS_SetClassProto(context, g_computedStyleClass, computedStyle);

        JSValue classList = JS_NewObject(context);
        static const JSCFunctionListEntry kClassListMethods[] = {
            JS_CFUNC_MAGIC_DEF("add", 1, CallClassList, kAdd),
            JS_CFUNC_MAGIC_DEF("remove", 1, CallClassList, kRemoveClass),
            JS_CFUNC_MAGIC_DEF("toggle", 1, CallClassList, kToggle),
            JS_CFUNC_MAGIC_DEF("contains", 1, CallClassList, kHas),
        };
        JS_SetPropertyFunctionList(context, classList, kClassListMethods, sizeof(kClassListMethods) / sizeof(kClassListMethods[0]));
        JS_SetClassProto(context, g_classListClass, classList);

        JSValue dataset = JS_NewObject(context);
        JS_SetClassProto(context, g_datasetClass, dataset);

        JSValue abortSignal = JS_NewObject(context);
        DefineProperty(context, abortSignal, "aborted", AbortSignalGet, nullptr, 0);
        DefineProperty(context, abortSignal, "reason", AbortSignalGet, nullptr, 1);
        DefineProperty(context, abortSignal, "onabort", AbortSignalGet, AbortSignalSetOnAbort, 2);
        static const JSCFunctionListEntry kAbortSignalMethods[] = {
            JS_CFUNC_DEF("throwIfAborted", 0, AbortSignalThrowIfAborted),
            JS_CFUNC_MAGIC_DEF("addEventListener", 2, AbortSignalListen, 1),
            JS_CFUNC_MAGIC_DEF("removeEventListener", 2, AbortSignalListen, 0),
        };
        JS_SetPropertyFunctionList(context, abortSignal, kAbortSignalMethods, sizeof(kAbortSignalMethods) / sizeof(kAbortSignalMethods[0]));
        JSValue abortSignalCtor = JS_NewCFunction2(context, AbortSignalConstructor, "AbortSignal", 0, JS_CFUNC_constructor, 0);
        Define(context, abortSignalCtor, "abort", AbortSignalStaticAbort, 0);
        JS_SetConstructor(context, abortSignalCtor, abortSignal);
        JS_SetClassProto(context, g_abortSignalClass, abortSignal);

        JSValue abortController = JS_NewObject(context);
        DefineProperty(context, abortController, "signal", AbortControllerGetSignal, nullptr, 0);
        Define(context, abortController, "abort", AbortControllerAbort, 0);
        JSValue abortControllerCtor = JS_NewCFunction2(context, AbortControllerConstructor, "AbortController", 0, JS_CFUNC_constructor, 0);
        JS_SetConstructor(context, abortControllerCtor, abortController);
        JS_SetClassProto(context, g_abortControllerClass, abortController);

        JSValue documentProto = JS_NewObjectProto(context, node);
        JSValue document = JS_NewObjectProto(context, documentProto);
        static const JSCFunctionListEntry kDocumentMethods[] = {
            JS_CFUNC_MAGIC_DEF("getElementById", 1, CallDocument, kById),
            JS_CFUNC_MAGIC_DEF("querySelector", 1, CallDocument, kQuery),
            JS_CFUNC_MAGIC_DEF("querySelectorAll", 1, CallDocument, kQueryAll),
            JS_CFUNC_MAGIC_DEF("createElement", 1, CallDocument, kCreateElement),
            JS_CFUNC_MAGIC_DEF("createElementNS", 1, CallDocument, kCreateElementNs),
            JS_CFUNC_MAGIC_DEF("createTextNode", 1, CallDocument, kCreateText),
            JS_CFUNC_MAGIC_DEF("createComment", 1, CallDocument, kCreateComment),
            JS_CFUNC_MAGIC_DEF("createDocumentFragment", 1, CallDocument, kCreateFragment),
            JS_CFUNC_MAGIC_DEF("createEvent", 1, CallDocument, kCreateEvent),
            JS_CFUNC_MAGIC_DEF("contains", 1, CallDocument, kContains),
            JS_CFUNC_MAGIC_DEF("addEventListener", 1, CallDocument, kListen),
            JS_CFUNC_MAGIC_DEF("removeEventListener", 1, CallDocument, kUnlisten),
            JS_CFUNC_MAGIC_DEF("dispatchEvent", 1, CallDocument, kDispatch),
        };
        JS_SetPropertyFunctionList(context, document, kDocumentMethods, sizeof(kDocumentMethods) / sizeof(kDocumentMethods[0]));
        DefineProperty(context, document, "body", GetDocument, nullptr, kBody);
        DefineProperty(context, document, "documentElement", GetDocument, nullptr, kBody);
        DefineProperty(context, document, "head", GetDocument, nullptr, kHead);
        DefineProperty(context, document, "nodeType", GetDocument, nullptr, kDocumentNodeType);
        DefineProperty(context, document, "nodeName", GetDocument, nullptr, kDocumentNodeName);
        DefineProperty(context, document, "childNodes", GetDocument, nullptr, kChildNodes);
        DefineProperty(context, document, "activeElement", GetDocument, nullptr, kActiveElement);
        DefineProperty(context, document, "parentNode", GetDocument, nullptr, kDocumentNull);
        DefineProperty(context, document, "parentElement", GetDocument, nullptr, kDocumentNull);
        DefineProperty(context, document, "ownerDocument", GetDocument, nullptr, kDocumentNull);
        DefineProperty(context, document, "firstChild", GetDocument, nullptr, kBody);
        DefineProperty(context, document, "lastChild", GetDocument, nullptr, kBody);
        DefineProperty(context, document, "nextSibling", GetDocument, nullptr, kDocumentNull);
        DefineProperty(context, document, "previousSibling", GetDocument, nullptr, kDocumentNull);
        DefineProperty(context, document, "nodeValue", GetDocument, SetDocumentNoop, kDocumentNull);
        DefineProperty(context, document, "data", GetDocument, SetDocumentNoop, kDocumentUndefined);
        DefineProperty(context, document, "textContent", GetDocument, SetDocumentNoop, kDocumentNull);
        DefineProperty(context, document, "isConnected", GetDocument, nullptr, kDocumentConnected);
        for (int i = 0; i < kEventCount; i++)
            DefineProperty(context, document, (std::string("on") + kEventNames[i].dom).c_str(), GetDocumentHandler, SetDocumentHandler, i);
        page.documentObject = document;

        defineInterface("Document", documentProto);
        JS_FreeValue(context, documentProto);
        JS_DefinePropertyValueStr(context, global, "window", JS_DupValue(context, global), JS_PROP_C_W_E);
        JS_DefinePropertyValueStr(context, global, "self", JS_DupValue(context, global), JS_PROP_C_W_E);
        JS_DefinePropertyValueStr(context, global, "document", JS_DupValue(context, document), JS_PROP_C_W_E);
        JS_DefinePropertyValueStr(context, global, "Event", eventCtor, JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE);
        JS_DefinePropertyValueStr(context, global, "CustomEvent", customEventCtor, JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE);
        JS_DefinePropertyValueStr(context, global, "AbortController", abortControllerCtor, JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE);
        JS_DefinePropertyValueStr(context, global, "AbortSignal", abortSignalCtor, JS_PROP_WRITABLE | JS_PROP_CONFIGURABLE);
        static const JSCFunctionListEntry kGlobalMethods[] = {
            JS_CFUNC_DEF("getComputedStyle", 1, GetComputedStyle),
            JS_CFUNC_MAGIC_DEF("addEventListener", 2, CallDocument, kListen),
            JS_CFUNC_MAGIC_DEF("removeEventListener", 2, CallDocument, kUnlisten),
            JS_CFUNC_MAGIC_DEF("dispatchEvent", 1, CallDocument, kDispatch),
            JS_CFUNC_MAGIC_DEF("setTimeout", 2, SetTimer, kTimeout),
            JS_CFUNC_MAGIC_DEF("setInterval", 2, SetTimer, kInterval),
            JS_CFUNC_MAGIC_DEF("requestAnimationFrame", 1, SetTimer, kFrame),
            JS_CFUNC_DEF("clearTimeout", 1, ClearTimer),
            JS_CFUNC_DEF("clearInterval", 1, ClearTimer),
            JS_CFUNC_DEF("cancelAnimationFrame", 1, ClearTimer),
        };
        JS_SetPropertyFunctionList(context, global, kGlobalMethods, sizeof(kGlobalMethods) / sizeof(kGlobalMethods[0]));
        for (int i = 0; i < kEventCount; i++)
            DefineProperty(context, global, (std::string("on") + kEventNames[i].dom).c_str(), GetDocumentHandler, SetDocumentHandler, kEventCount + i);

        JSValue console = JS_NewObject(context);
        static const JSCFunctionListEntry kConsoleMethods[] = {
            JS_CFUNC_MAGIC_DEF("log", 1, Console, (int)Rml::Log::LT_INFO),
            JS_CFUNC_MAGIC_DEF("info", 1, Console, (int)Rml::Log::LT_INFO),
            JS_CFUNC_MAGIC_DEF("debug", 1, Console, (int)Rml::Log::LT_DEBUG),
            JS_CFUNC_MAGIC_DEF("warn", 1, Console, (int)Rml::Log::LT_WARNING),
            JS_CFUNC_MAGIC_DEF("error", 1, Console, (int)Rml::Log::LT_ERROR),
        };
        JS_SetPropertyFunctionList(context, console, kConsoleMethods, sizeof(kConsoleMethods) / sizeof(kConsoleMethods[0]));
        JS_DefinePropertyValueStr(context, global, "console", console, JS_PROP_C_W_E);

        JSValue game = JS_NewObject(context);
        static const JSCFunctionListEntry kGameMethods[] = {
            JS_CFUNC_DEF("post", 2, PostToHost),
            JS_CFUNC_DEF("on", 2, OnPost),
        };
        JS_SetPropertyFunctionList(context, game, kGameMethods, sizeof(kGameMethods) / sizeof(kGameMethods[0]));
        JS_DefinePropertyValueStr(context, global, "game", game, JS_PROP_C_W_E);
        JS_FreeValue(context, global);
    }

    // Frees the runtime and everything in it; the page object stays.
    void Shutdown(Page& page)
    {
        if (page.context == nullptr)
            return;
        JSContext* context = page.context;
        page.deadline = Now() + 1e9;
        page.timedOut = false;
        std::vector<std::pair<std::string, SyntheticListener*>> synthetic = std::move(page.synthetic);
        page.synthetic.clear();
        Rml::Element* aliveDoc = page.alive.get();
        for (auto& [type, listener] : synthetic)
        {
            listener->page = nullptr;
            if (aliveDoc != nullptr)
                aliveDoc->RemoveEventListener(type, listener, true);
        }

        page.entered.clear();
        page.heldRange.reset();
        page.focusedControl.reset();
        page.focusedValue.clear();
        page.lastFocused.reset();
        g_clickToggles.erase(std::remove_if(g_clickToggles.begin(), g_clickToggles.end(),
            [&page](const PendingClick& c) { return c.page == &page; }), g_clickToggles.end());
        std::map<uint32_t, Timer> timers = std::move(page.timers);
        page.timers.clear();
        for (auto& [id, timer] : timers)
            FreeTimer(page, timer);
        for (auto& [name, function] : page.posted)
            JS_FreeValue(context, function);
        page.posted.clear();
        for (auto& [serial, event] : page.events)
            JS_FreeValue(context, event);
        page.events.clear();
        FreeRejections(page);
        JS_FreeValue(context, page.documentObject);
        JS_FreeValue(context, page.group);
        JS_FreeValue(context, page.fragmentProto);
        JS_FreeValue(context, page.textProto);
        JS_FreeValue(context, page.commentProto);
        JS_FreeValue(context, page.htmlElementProto);
        for (auto& [tag, proto] : page.tagProtos)
            JS_FreeValue(context, proto);
        page.tagProtos.clear();
        JS_FreeValue(context, page.customEventProto);
        page.documentObject = page.group = page.fragmentProto = page.textProto = page.commentProto = page.htmlElementProto = page.customEventProto = JS_UNDEFINED;
        page.context = nullptr;
        JS_FreeContext(context);
        JS_FreeRuntime(page.runtime); // finalizes what is left, which queues its elements
        page.runtime = nullptr;
        page.graveyard.clear();
    }
}

void SetLimits(uint64_t memoryBytes, uint32_t stackBytes, double milliseconds, double frameMilliseconds)
{
    g_frameTime = frameMilliseconds > 0 ? frameMilliseconds : 8.0;
    g_memoryLimit = memoryBytes != 0 ? memoryBytes : 64 * 1024 * 1024;
    g_stackLimit = stackBytes != 0 ? stackBytes : 512 * 1024;
    g_timeLimit = milliseconds > 0 ? milliseconds : 50.0;
}

// The language a page gets. Not WeakRef and FinalizationRegistry, whose callbacks would run when memory is freed, at no
// time of the game's choosing. SharedArrayBuffer and Atomics are patched out (quickjs-patches/).
static JSContext* NewContext(JSRuntime* runtime)
{
    JSContext* context = JS_NewContextRaw(runtime);
    if (context != nullptr &&
        (JS_AddIntrinsicBaseObjects(context) != 0 || JS_AddIntrinsicDate(context) != 0 || JS_AddIntrinsicEval(context) != 0 ||
            JS_AddIntrinsicRegExp(context) != 0 || JS_AddIntrinsicJSON(context) != 0 || JS_AddIntrinsicProxy(context) != 0 ||
            JS_AddIntrinsicMapSet(context) != 0 || JS_AddIntrinsicTypedArrays(context) != 0 ||
            JS_AddIntrinsicPromise(context) != 0 || JS_AddIntrinsicAToB(context) != 0 || JS_AddPerformance(context) != 0))
    {
        JS_FreeContext(context);
        return nullptr;
    }

    return context;
}

void Initialise()
{
    Rml::Factory::RegisterEventInstancer(&g_eventInstancer);
    g_owners.clear(); // the numbers of owners are the host's, and another one now
    g_userInputs.clear();
    g_clickToggles.clear();
}

Page* Create(Rml::ElementDocument* document, uint32_t writer)
{
    auto page = std::make_unique<Page>();
    page->document = document;
    page->alive = document->GetObserverPtr();
    page->writer = writer;
    page->url = Rml::StringUtilities::Replace(document->GetSourceURL(), '|', ':');
    page->timeLimit = g_timeLimit;
    page->memoryLimit = g_memoryLimit;
    page->group = page->documentObject = page->fragmentProto = page->textProto = page->commentProto = page->htmlElementProto = page->customEventProto = JS_UNDEFINED;
    page->runtime = JS_NewRuntime2(&g_allocator, page.get());
    if (page->runtime == nullptr)
        return nullptr;
    JS_SetMemoryLimit(page->runtime, (size_t)page->memoryLimit);
    JS_SetInterruptHandler(page->runtime, Interrupt, page.get());
    JS_SetHostPromiseRejectionTracker(page->runtime, RejectionTracker, page.get());
    page->context = NewContext(page->runtime);
    if (page->context == nullptr || !SetUpClasses(*page))
    {
        if (page->context != nullptr)
            JS_FreeContext(page->context);
        JS_FreeRuntime(page->runtime);
        Rml::Log::Message(Rml::Log::LT_ERROR, "%s: no memory for its scripts", page->url.c_str());
        return nullptr;
    }

    JS_SetContextOpaque(page->context, page.get());
    page->group = NewGroup(*page, nullptr);
    SetUpGlobals(*page);
    if (JS_IsException(page->group) || JS_HasException(page->context))
    {
        Rml::Log::Message(Rml::Log::LT_ERROR, "%s: no memory for its scripts", page->url.c_str());
        Shutdown(*page);
        return nullptr;
    }

    const char* sources[] = { "mouseover", "mouseout", "mousedown", "mouseup", "click", "drag", "keydown", "textinput", "focus", "blur", "change" };
    for (const char* type : sources)
    {
        auto* listener = new SyntheticListener();
        listener->page = page.get();
        page->synthetic.emplace_back(type, listener);
        document->AddEventListener(type, listener, true);
    }

    return page.release();
}

void Run(Page* page, const std::string& code, const std::string& file, int line)
{
    Entry entry(*page);
    if (!entry)
        return;
    if (code.size() > kMaxSource)
    {
        Error(*page, "a script larger than 4 MiB is not run: " + file);
        return;
    }

    // The lines before the script are blank, so that an error says the line of the document.
    std::string source = std::string((size_t)std::max(line - 1, 0), '\n') + code;
    JSValue result = JS_Eval(page->context, source.c_str(), source.size(), file.c_str(), JS_EVAL_TYPE_GLOBAL);
    if (JS_IsException(result))
        ReportException(*page);
    JS_FreeValue(page->context, result);
}

void Destroy(Page* page)
{
    if (page->depth > 0 || page->pins > 0)
    {
        page->destroyed = true; // the entry or loop that holds it deletes it
        return;
    }

    EnterScript();
    Shutdown(*page);
    LeaveScript();
    delete page;
}

static void Deliver(Page& page, const std::string& name, const std::string& json);

void BeginFrame()
{
    for (auto& [writer, owner] : g_owners)
    {
        owner.slow = owner.waited ? owner.slow + 1 : std::max(owner.slow - 1, 0);
        owner.waited = false;
        owner.used = std::max(0.0, owner.used - g_frameTime);
        // The game is only slowed: without its pages there may be no menu to leave it by.
        if (writer != 0 && owner.slow >= kMaxSlowFrames)
            owner.off = true;
    }
}

void Update(Page* page)
{
    if (page->off || page->destroyed || page->context == nullptr || page->depth > 0)
        return;
    if (g_owners[page->writer].off)
    {
        page->off = true;
        Error(*page, "its scripts are turned off: the pages of this mod took more than their time of the frame for too long");
        EnterScript();
        Shutdown(*page);
        LeaveScript();
        return;
    }
    for (auto& [serial, event] : page->events)
        JS_FreeValue(page->context, event);
    page->events.clear();

    // A handler may close the document, and the page with it: Pin keeps the page alive until Update returns.
    Pin pin(*page);
    Rml::ObserverPtr<Rml::Element> alive = page->document->GetObserverPtr();
    while (!page->waiting.empty() && HasTimeInFrame(*page))
    {
        auto [name, json] = std::move(page->waiting.front());
        page->waiting.pop_front();
        page->waitingBytes -= name.size() + json.size();
        Deliver(*page, name, json);
        if (!alive || page->off || page->destroyed || page->document->GetParentNode() == nullptr)
            return;
    }

    if (!page->timers.empty())
        RunTimers(*page);
}

bool Post(Page* page, const std::string& name, const std::string& json)
{
    if (page->off || page->destroyed || page->context == nullptr || page->posted.count(name) == 0 || json.size() > kMaxText || JsonDepth(json) > kMaxJsonDepth)
        return false;
    // In the order they were posted: what waits goes first.
    if (!page->waiting.empty() || (g_entries == 0 && !HasTimeInFrame(*page)))
    {
        if (page->waiting.size() >= kMaxWaiting || page->waitingBytes + name.size() + json.size() > kMaxWaitingBytes)
        {
            Error(*page, "messages posted to it are dropped: too many wait for its scripts");
            return false;
        }

        g_owners[page->writer].waited = true;
        page->waitingBytes += name.size() + json.size();
        page->waiting.emplace_back(name, json);
        return true;
    }

    Deliver(*page, name, json);
    return true;
}

static void Deliver(Page& page, const std::string& name, const std::string& json)
{
    Share share(page);
    Entry entry(page);
    auto found = page.posted.find(name);
    if (!entry || found == page.posted.end())
        return;
    JSContext* context = page.context;
    JSValue function = JS_DupValue(context, found->second);
    JSValue value = JS_ParseJSON(context, json.c_str(), json.size(), "[posted]");
    if (JS_IsException(value))
        ReportException(page);
    else
    {
        JSValueConst argument = value;
        JSValue result = JS_Call(context, function, JS_UNDEFINED, 1, &argument);
        if (JS_IsException(result))
            ReportException(page);
        JS_FreeValue(context, result);
    }

    JS_FreeValue(context, value);
    JS_FreeValue(context, function);
}

size_t MemoryUsed(const Page* page)
{
    if (page->runtime == nullptr)
        return 0;
    JSMemoryUsage usage;
    JS_ComputeMemoryUsage(page->runtime, &usage);
    return (size_t)usage.malloc_size;
}

bool IsRunning() { return g_entries > 0; }
}
