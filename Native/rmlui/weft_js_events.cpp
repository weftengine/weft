#include "weft_js_internal.h"

namespace weft::js::detail
{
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


} // namespace weft::js::detail
