#include "weft_js_internal.h"

namespace weft::js::detail
{
    uint64_t g_memoryLimit = 64 * 1024 * 1024;
    uint32_t g_stackLimit = 512 * 1024;
    double g_timeLimit = 50.0;
    double g_frameTime = 8.0;
    double g_hostTime = 0;
    int g_entries = 0;
    char* g_stackTop = nullptr;

    JSClassID g_nodeClass = 0, g_groupClass = 0, g_eventClass = 0, g_styleClass = 0, g_computedStyleClass = 0, g_classListClass = 0, g_datasetClass = 0;
    JSClassID g_abortControllerClass = 0, g_abortSignalClass = 0;

    uint64_t NumberedEvent::count = 0;
    std::vector<ActiveUserInput> g_userInputs;
    std::vector<PendingClick> g_clickToggles;
    NumberedEventInstancer g_eventInstancer;
    std::unordered_map<uint32_t, Owner> g_owners;

    Rml::EventPtr NumberedEventInstancer::InstanceEvent(Rml::Element* target, Rml::EventId id, const Rml::String& type, const Rml::Dictionary& parameters, bool interruptible)
    {
        return Rml::EventPtr(new NumberedEvent(target, id, type, parameters, interruptible));
    }

    void NumberedEventInstancer::ReleaseEvent(Rml::Event* event)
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

    void LogOnce(Page& page, Rml::Log::Type type, const std::string& message)
    {
        if (page.logged.size() < kMaxLogged && page.logged.insert(message).second)
            Rml::Log::Message(type, "%s", message.c_str());
    }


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
    JSValue Adopt(Page& page, Rml::ElementPtr owned, bool isFragment, bool isComment)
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


    Self::Self(JSContext* context, JSValueConst value) : page(PageOf(context))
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

    bool StringOf(JSContext* context, JSValueConst value, std::string& into, size_t limit)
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


} // namespace weft::js::detail
