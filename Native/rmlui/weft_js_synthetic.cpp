#include "weft_js_internal.h"

namespace weft::js::detail
{
    void FreeRejections(Page& page)
    {
        for (auto& [promise, reason] : page.rejections)
        {
            JS_FreeValue(page.context, promise);
            JS_FreeValue(page.context, reason);
        }

        page.rejections.clear();
    }


    Entry::Entry(Page& page) : page(page)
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

    Entry::~Entry()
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

    void Entry::Finish()
    {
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

        page.deadline = Now() + 1e9;
        page.timedOut = false;
        if (page.detached > std::max<size_t>(128, page.nodes.size() / 2))
            CollectGarbage(page);
        if (page.touched > page.nodes.size() / 2 + 64)
            Sweep(page);
        page.graveyard.clear();
    }

    Pin::Pin(Page& page) : page(page) { page.pins++; }

    Pin::~Pin()
    {
        if (--page.pins == 0 && page.depth == 0 && page.destroyed)
        {
            EnterScript();
            Shutdown(page);
            LeaveScript();
            delete &page;
        }
    }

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


} // namespace weft::js::detail
