#include "weft_js_internal.h"

namespace weft::js::detail
{
    // ---- The tree ----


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


} // namespace weft::js::detail
