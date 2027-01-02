#pragma once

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
namespace detail
{
    constexpr size_t kMaxNodeUnits = 50000;
    constexpr size_t kMaxTreeDepth = 256;
    constexpr size_t kMaxText = 1024 * 1024;
    constexpr size_t kMaxSelector = 512;
    constexpr size_t kMaxSource = 4 * 1024 * 1024;
    constexpr int kMaxJsonDepth = 64;
    constexpr int kMaxEntries = 8;
    constexpr int kMaxDispatchDepth = 16;
    constexpr int kMaxStrikes = 3;
    constexpr int kMaxVarArgs = 4096;
    constexpr size_t kMaxTimers = 4096;
    constexpr size_t kMaxListeners = 50000;
    constexpr size_t kMaxLogged = 100;
    constexpr int kMaxConsole = 100;
    constexpr size_t kBigAllocation = 64 * 1024;
    constexpr int kMaxSlowFrames = 600;
    constexpr size_t kMaxWaiting = 1024;
    constexpr size_t kMaxWaitingBytes = 4 * 1024 * 1024;

    extern uint64_t g_memoryLimit;
    extern uint32_t g_stackLimit;
    extern double g_timeLimit;
    extern double g_frameTime;
    extern double g_hostTime;
    extern int g_entries;
    extern char* g_stackTop;

    inline double Now() { return std::chrono::duration<double, std::milli>(std::chrono::steady_clock::now().time_since_epoch()).count(); }
    inline double GameSeconds() { return Rml::GetSystemInterface()->GetElapsedTime(); }

    extern JSClassID g_nodeClass, g_groupClass, g_eventClass, g_styleClass, g_computedStyleClass, g_classListClass, g_datasetClass;
    extern JSClassID g_abortControllerClass, g_abortSignalClass;

    enum SyntheticKind { kSynEnter, kSynLeave, kSynContextMenu, kSynFocusIn, kSynFocusOut, kSynInput, kSynChange, kSyntheticCount };
    enum Relative { kParent, kFirst, kLast, kNext, kPrevious, kParentElement, kFirstElement, kLastElement, kNextElement, kPreviousElement };
    enum SiblingEdit { kBefore, kAfter, kReplaceWith };
    enum NodeProperty { kNodeType, kNodeName, kNodeValue, kData, kTextContent, kIsConnected, kOwnerDocument };
    enum ElementProperty { kTagName, kLocalName, kId, kClassName, kType, kValue, kChecked, kDisabled, kSelected, kSelectedIndex, kInnerHtml, kNamespace, kAttributes, kOptions };
    enum StyleMethod { kSetProperty, kRemoveProperty, kGetPropertyValue };
    enum ClassMethod { kAdd, kRemoveClass, kToggle, kHas };
    enum EventMethod { kPreventDefault, kStopPropagation, kStopImmediate, kInitEvent };
    enum DocumentMethod { kById, kQuery, kQueryAll, kCreateElement, kCreateElementNs, kCreateText, kCreateComment, kCreateFragment, kCreateEvent, kContains, kListen, kUnlisten, kDispatch };
    enum DocumentProperty { kBody, kHead, kDocumentNodeType, kDocumentNodeName, kChildNodes, kActiveElement, kDocumentNull, kDocumentUndefined, kDocumentConnected };
    enum TimerKind { kTimeout, kInterval, kFrame };

    struct NodeData;
    struct Listening;

    struct SyntheticListener final : public Rml::EventListener
    {
        Page* page = nullptr;
        void ProcessEvent(Rml::Event& event) override;
        void OnDetach(Rml::Element*) override;
    };

    struct NumberedEvent final : public Rml::Event
    {
        NumberedEvent(Rml::Element* target, Rml::EventId id, const Rml::String& type, const Rml::Dictionary& parameters, bool interruptible)
            : Rml::Event(target, id, type, parameters, interruptible), serial(++count) {}

        uint64_t serial;
        static uint64_t count;
    };

    struct ActiveUserInput
    {
        uint64_t serial = 0;
        Rml::ObserverPtr<Rml::Element> control;
    };
    extern std::vector<ActiveUserInput> g_userInputs;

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
    extern std::vector<PendingClick> g_clickToggles;

    struct NumberedEventInstancer final : public Rml::EventInstancer
    {
        Rml::EventPtr InstanceEvent(Rml::Element* target, Rml::EventId id, const Rml::String& type, const Rml::Dictionary& parameters, bool interruptible) override;
        void ReleaseEvent(Rml::Event* event) override;
        void Release() override {}
    };
    extern NumberedEventInstancer g_eventInstancer;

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
        bool handler;
        bool windowHandler;
        bool passive;
    };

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
        Rml::ElementPtr owned;
        JSValue self;
        JSValue group;
        JSValue style;
        JSValue classList;
        JSValue dataset;
        std::vector<std::unique_ptr<Listening>> listening;
        std::string data;
        std::map<std::string, size_t> customStyleUnits;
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
        Rml::Element* root = nullptr;
        std::unordered_map<NodeData*, JSValue> members;
    };

    struct Timer
    {
        double due = 0;
        double interval = -1;
        bool frame = false;
        JSValue function;
        std::vector<JSValue> arguments;
    };

    struct Owner
    {
        double used = 0;
        int slow = 0;
        bool waited = false;
        bool told = false;
        bool off = false;
    };
    extern std::unordered_map<uint32_t, Owner> g_owners;

    struct EventData
    {
        Rml::Event* event = nullptr;
        bool prevented = false;
        bool stopped = false;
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

    struct EventSpec
    {
        const char* dom;
        const char* rml;
        int synthetic;
        bool bubbles;
        bool cancelable;
    };

    inline constexpr EventSpec kEventNames[] = {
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
    inline constexpr int kEventCount = (int)(sizeof(kEventNames) / sizeof(kEventNames[0]));

    extern const JSMallocFunctions g_allocator;
    extern JSClassExoticMethods g_styleExotic;
    extern JSClassExoticMethods g_computedStyleExotic;
    extern JSClassExoticMethods g_datasetExotic;
} // namespace detail

struct Page
{
    Rml::ElementDocument* document = nullptr;
    Rml::ObserverPtr<Rml::Element> alive;
    uint32_t writer = 0;
    std::string url;
    JSRuntime* runtime = nullptr;
    JSContext* context = nullptr;

    std::unordered_map<Rml::Element*, detail::NodeData*> nodes;
    JSValue group;    // what is in the document
    JSValue documentObject;
    JSValue fragmentProto;
    JSValue textProto;
    JSValue commentProto;
    JSValue htmlElementProto;
    std::unordered_map<std::string, JSValue> tagProtos;
    JSValue customEventProto;
    std::map<uint32_t, detail::Timer> timers;
    uint32_t nextTimer = 1;
    std::map<std::string, JSValue> posted; // game.on
    std::vector<std::pair<uint64_t, JSValue>> events;
    std::deque<std::pair<std::string, std::string>> waiting; // messages: name, JSON
    size_t waitingBytes = 0;
    std::vector<std::pair<JSValue, JSValue>> rejections; // promise, reason
    std::vector<Rml::ElementPtr> graveyard;
    std::set<std::string> logged;

    std::vector<std::pair<std::string, detail::SyntheticListener*>> synthetic;
    size_t syntheticCounts[detail::kSyntheticCount] = {};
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
    int consoleLeft = detail::kMaxConsole;
    double timeLimit = 50.0;
    uint64_t memoryLimit = 0;
    bool off = false;       // its scripts no longer run
    bool destroyed = false; // the document is gone
};

namespace detail
{
    inline Page* PageOf(JSContext* context) { return static_cast<Page*>(JS_GetContextOpaque(context)); }
    void LogOnce(Page& page, Rml::Log::Type type, const std::string& message);
    inline void Error(Page& page, const std::string& message) { LogOnce(page, Rml::Log::LT_ERROR, page.url + ": " + message); }

    class Share
    {
    public:
        explicit Share(const Page& page) : owner(g_owners[page.writer]), start(Now()), host(g_hostTime) {}
        ~Share() { owner.used = std::min(owner.used + std::max(0.0, Now() - start - (g_hostTime - host)), g_timeLimit + g_frameTime); }
        Share(const Share&) = delete;
        Share& operator=(const Share&) = delete;

    private:
        Owner& owner;
        double start, host;
    };

    bool HasTimeInFrame(Page& page);
    bool Expired(Page& page);
    JSValue ThrowInterrupted(JSContext* context);
    int Interrupt(JSContext*, void* opaque);
    std::string Text(JSContext* context, JSValueConst value);
    void ReportError(Page& page, JSValueConst error);
    void ReportException(Page& page);
    void RejectionTracker(JSContext* context, JSValueConst promise, JSValueConst reason, bool isHandled, void* opaque);
    inline size_t ByteUnits(size_t bytes) { return (bytes + 1023) / 1024; }
    size_t UnitsOf(Page& page, Rml::Element* element);
    NodeData* Found(Page& page, Rml::Element* element);
    JSValue NewGroup(Page& page, Rml::Element* root);
    void Join(Page& page, NodeData* node, JSValueConst group);
    JSValue GroupFor(Page& page, Rml::Element* element);
    void Regroup(Page& page, Rml::Element* element);
    void Sweep(Page& page);
    void CollectGarbage(Page& page);
    bool Charge(Page& page, size_t units);
    JSValue Wrap(Page& page, Rml::Element* element);
    JSValue NewNodeObject(Page& page, Rml::Element* element, bool isFragment = false, bool isComment = false);
    JSValue Adopt(Page& page, Rml::ElementPtr owned, bool isFragment = false, bool isComment = false);
    void NodeFinalizer(JSRuntime* runtime, JSValueConst value);
    void NodeMark(JSRuntime* runtime, JSValueConst value, JS_MarkFunc* mark);
    void GroupFinalizer(JSRuntime* runtime, JSValueConst value);
    void GroupMark(JSRuntime* runtime, JSValueConst value, JS_MarkFunc* mark);
    Rml::Element* ElementOf(Page& page, NodeData* node);

    struct Self
    {
        Page* page;
        NodeData* node = nullptr;
        Rml::Element* element = nullptr;
        Self(JSContext* context, JSValueConst value);
        explicit operator bool() const { return element != nullptr; }
    };

    bool StringOf(JSContext* context, JSValueConst value, std::string& into, size_t limit = kMaxText);
    inline JSValue String(JSContext* context, const std::string& text) { return JS_NewStringLen(context, text.data(), text.size()); }

#define SELF() Self self(context, thisValue); if (!self) return JS_EXCEPTION
#define STRING(name, value) std::string name; if (!StringOf(context, value, name)) return JS_EXCEPTION
#define STILL() if (self.node->element.get() != self.element) return JS_ThrowTypeError(context, "the element is gone")
#define ARGUMENT(i) (argc > (i) ? argv[i] : JS_UNDEFINED)

    using Function = JSValue (*)(JSContext*, JSValueConst, int, JSValueConst*);

    bool InDocument(Page& page, Rml::Element* element);
    bool IsTextEntryControl(const Rml::Element* element);
    Rml::Element* PublicNode(Rml::Element* element);
    Rml::Element* NormalizeTarget(Page& page, Rml::Element* element);

    // weft_js_tree.cpp
    JSValue GetRelative(JSContext* context, JSValueConst thisValue, int which);
    JSValue GetChildElementCount(JSContext* context, JSValueConst thisValue, int);
    JSValue GetChildren(JSContext* context, JSValueConst thisValue, int elementsOnly);
    bool DetachHeldChildren(Page& page, NodeData* parentNode, Rml::Element* parent);
    bool ClearChildren(Page& page, NodeData* parentNode, Rml::Element* parent);
    JSValue AppendChild(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue InsertBefore(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue RemoveChild(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue ReplaceChild(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue Remove(JSContext* context, JSValueConst thisValue, int, JSValueConst*);
    JSValue EditAtSelf(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv, int where);
    JSValue AppendNodes(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue PrependNodes(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue ReplaceChildren(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue CloneNode(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue Contains(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue MatchesSelector(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue ClosestSelector(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    void FreeValues(JSContext* context, std::vector<JSValue>& values);
    bool IsContextAlive(const Rml::Context* context);

    // weft_js_elements.cpp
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

    bool IsCheckableInput(const Rml::Element* element, bool& isRadio);
    Rml::Element* FindCheckedRadio(Page& page, Rml::Element* radio);
    PendingClick* PendingClickOf(uint64_t serial);
    bool IsRangeInput(const Rml::Element* element);
    void PushUserInput(const Rml::Event& event, Rml::Element* control);
    bool IsUserChange(Page& page, const Rml::Event& event);
    bool IsChangeSuppressed(Page& page, const Rml::Event& event);
    JSValue GetNode(JSContext* context, JSValueConst thisValue, int which);
    JSValue SetNode(JSContext* context, JSValueConst thisValue, JSValueConst value, int which);
    JSValue GetElement(JSContext* context, JSValueConst thisValue, int which);
    JSValue SetElement(JSContext* context, JSValueConst thisValue, JSValueConst value, int which);
    JSValue GetAttribute(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue SetAttribute(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue HasAttribute(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue RemoveAttribute(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue Focus(JSContext* context, JSValueConst thisValue, int, JSValueConst*);
    JSValue Blur(JSContext* context, JSValueConst thisValue, int, JSValueConst*);
    JSValue Click(JSContext* context, JSValueConst thisValue, int, JSValueConst*);
    JSValue GetRect(JSContext* context, JSValueConst thisValue, int, JSValueConst*);
    bool IsRadioControl(const Rml::Element* element);
    bool IsCheckboxControl(const Rml::Element* element);
    Rml::Element* FindCheckedRadioInGroup(Rml::Element* radio);
    void SetCheckedSilent(Page& page, Rml::Element* element, bool checked);

    // weft_js_style.cpp
    void HeldFinalizer(JSRuntime*, JSValueConst value);
    void HeldMark(JSRuntime* runtime, JSValueConst value, JS_MarkFunc* mark);
    JSValue CallStyle(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv, int which);
    JSValue CallClassList(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv, int which);
    JSValue CallComputedStyle(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv, int which);
    JSValue GetComputedStyle(JSContext* context, JSValueConst, int argc, JSValueConst* argv);
    JSValue GetStyleObject(JSContext* context, JSValueConst thisValue, int which);
    JSValue SetStyleObject(JSContext* context, JSValueConst thisValue, JSValueConst value, int);

    // weft_js_events.cpp
    const EventSpec* FindEvent(std::string_view type);
    int SyntheticIndex(const std::string& type);
    bool IsBubblingEvent(const std::string& type);
    bool IsCancelableEvent(const std::string& type);
    int RmlPhaseToDom(Rml::EventPhase phase);
    const char* RmlNameOf(const std::string& type);
    Listening* ListeningOf(NodeData* node, const std::string& type, bool capture);
    bool Same(JSValueConst a, JSValueConst b);
    void SeedEnterLeave(Page& page);
    void DetachEmptyListening(NodeData* node, Listening* target);
    void RemoveCallback(Page& page, NodeData* node, Listening& listening, size_t at);
    Listening* EnsureListening(Page& page, NodeData* node, const std::string& type, bool capture);
    JSValue ListenOn(JSContext* context, Self& self, int argc, JSValueConst* argv, bool add);
    JSValue AddEventListener(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue RemoveEventListener(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue GetHandler(JSContext* context, JSValueConst thisValue, int which);
    JSValue SetHandler(JSContext* context, JSValueConst thisValue, JSValueConst value, int which);
    JSValue GetDocumentHandler(JSContext* context, JSValueConst, int which);
    JSValue SetDocumentHandler(JSContext* context, JSValueConst, JSValueConst value, int which);
    EventData* EventOf(JSValueConst value);
    void EventFinalizer(JSRuntime*, JSValueConst value);
    JSValue CallEvent(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv, int which);
    JSValue GetEventFlag(JSContext* context, JSValueConst thisValue, int which);
    JSValue NewEventObject(JSContext* context, JSValueConst proto, const std::string& type, bool bubbles, bool cancelable, bool composed, bool custom, JSValue detail);
    JSValue CreateEvent(JSContext* context, Page& page, int argc, JSValueConst* argv);
    JSValue EventConstructor(JSContext* context, JSValueConst newTarget, int argc, JSValueConst* argv);
    JSValue CustomEventConstructor(JSContext* context, JSValueConst newTarget, int argc, JSValueConst* argv);
    JSValue EventObject(Page& page, Rml::Event& event);

    // weft_js_document.cpp
    AbortSignalData* SignalOf(JSValueConst value);
    void AbortSignalFinalizer(JSRuntime* runtime, JSValueConst value);
    void AbortSignalMark(JSRuntime* runtime, JSValueConst value, JS_MarkFunc* mark);
    void AbortControllerFinalizer(JSRuntime* runtime, JSValueConst value);
    void AbortControllerMark(JSRuntime* runtime, JSValueConst value, JS_MarkFunc* mark);
    JSValue AbortSignalConstructor(JSContext* context, JSValueConst, int, JSValueConst*);
    JSValue AbortSignalGet(JSContext* context, JSValueConst thisValue, int which);
    JSValue AbortSignalSetOnAbort(JSContext* context, JSValueConst thisValue, JSValueConst value, int);
    JSValue AbortSignalThrowIfAborted(JSContext* context, JSValueConst thisValue, int, JSValueConst*);
    JSValue AbortSignalStaticAbort(JSContext* context, JSValueConst, int argc, JSValueConst* argv);
    JSValue AbortSignalListen(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv, int add);
    JSValue AbortControllerConstructor(JSContext* context, JSValueConst, int, JSValueConst*);
    JSValue AbortControllerGetSignal(JSContext* context, JSValueConst thisValue, int);
    JSValue AbortControllerAbort(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);
    JSValue ElementQuery(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv, int all);
    JSValue CallDocument(JSContext* context, JSValueConst, int argc, JSValueConst* argv, int which);
    JSValue SetDocumentNoop(JSContext*, JSValueConst, JSValueConst, int);
    JSValue GetDocument(JSContext* context, JSValueConst, int which);
    JSValue SetTimer(JSContext* context, JSValueConst, int argc, JSValueConst* argv, int kind);
    void FreeTimer(Page& page, Timer& timer);
    JSValue ClearTimer(JSContext* context, JSValueConst, int argc, JSValueConst* argv);
    void RunTimers(Page& page);
    JSValue Console(JSContext* context, JSValueConst, int argc, JSValueConst* argv, int type);
    int JsonDepth(const std::string& json);
    JSValue PostToHost(JSContext* context, JSValueConst, int argc, JSValueConst* argv);
    JSValue OnPost(JSContext* context, JSValueConst, int argc, JSValueConst* argv);

    // weft_js_synthetic.cpp
    void FreeRejections(Page& page);

    class Entry
    {
    public:
        explicit Entry(Page& page);
        ~Entry();
        Entry(const Entry&) = delete;
        Entry& operator=(const Entry&) = delete;
        explicit operator bool() const { return entered; }
    private:
        Page& page;
        std::optional<WriterScope> writer;
        bool entered = false;
        void Finish();
    };

    class Pin
    {
    public:
        explicit Pin(Page& page);
        ~Pin();
        Pin(const Pin&) = delete;
        Pin& operator=(const Pin&) = delete;
    private:
        Page& page;
    };

    bool DispatchEventOnNode(Page& page, Rml::Element* targetEl, const std::string& type, JSValueConst eventObj, EventData* data, bool resetPrevented);
    JSValue DispatchEvent(JSContext* context, JSValueConst thisValue, int argc, JSValueConst* argv);

    // weft_js.cpp
    void Shutdown(Page& page);
} // namespace detail
} // namespace weft::js
