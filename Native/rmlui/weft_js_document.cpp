#include "weft_js_internal.h"

namespace weft::js::detail
{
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


} // namespace weft::js::detail
