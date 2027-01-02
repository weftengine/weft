#include "weft_rmlui_internal.h"

using namespace weft::rmlui_detail;
using weft::IsContextRoot;

extern "C"
{
    // ---- Elements ----

    WEFT_RMLUI_API void ar_element_release(ArElement element)
    {
        if (Slot* slot = SlotOf(element))
            FreeSlot(*slot);
    }

    WEFT_RMLUI_API uint32_t ar_element_writer(ArElement element)
    {
        Rml::Element* e = Get(element);
        return e != nullptr ? e->writers.code : 0;
    }

    WEFT_RMLUI_API bool ar_element_is_alive(ArElement element) { return Get(element) != nullptr; }

    WEFT_RMLUI_API uint64_t ar_element_identity(ArElement element) { return (uint64_t)(uintptr_t)Get(element); }

    WEFT_RMLUI_API bool ar_element_append_child(ArElement parent, ArElement child)
    {
        Rml::Element* parentElement = Get(parent);
        Slot* childSlot = SlotOf(child);
        if (parentElement == nullptr || weft::IsText(parentElement) || childSlot == nullptr)
            return false;
        if (weft::DepthOf(parentElement) + weft::HeightOf(childSlot->owned.get()) > weft::kMaxDomTreeDepth || !CanAdopt(parentElement, *childSlot))
            return false;
        parentElement->AppendChild(std::move(childSlot->owned));
        return true;
    }

    WEFT_RMLUI_API bool ar_element_insert_before(ArElement parent, ArElement child, ArElement before)
    {
        Rml::Element* parentElement = Get(parent);
        Slot* childSlot = SlotOf(child);
        if (parentElement == nullptr || weft::IsText(parentElement) || childSlot == nullptr)
            return false;
        if (weft::DepthOf(parentElement) + weft::HeightOf(childSlot->owned.get()) > weft::kMaxDomTreeDepth || !CanAdopt(parentElement, *childSlot))
            return false;
        if (parentElement == nullptr || childSlot == nullptr || !CanAdopt(parentElement, *childSlot))
            return false;
        Rml::Element* anchor = before != 0 ? Get(before) : nullptr;
        if (before != 0 && (anchor == nullptr || anchor->GetParentNode() != parentElement))
            return false;
        if (anchor == nullptr)
            parentElement->AppendChild(std::move(childSlot->owned));
        else
            parentElement->InsertBefore(std::move(childSlot->owned), anchor);
        return true;
    }

    WEFT_RMLUI_API bool ar_element_remove_child(ArElement parent, ArElement child)
    {
        Rml::Element* parentElement = Get(parent);
        Slot* childSlot = SlotOf(child);
        Rml::Element* childElement = childSlot != nullptr ? childSlot->observer.get() : nullptr;
        Rml::Element* container = parentElement != nullptr ? weft::Container(parentElement) : nullptr;
        if (container == nullptr || childElement == nullptr || childElement->GetParentNode() != container || IsPartOfControl(childElement))
            return false;
        Rml::ElementPtr taken = container->RemoveChild(childElement);
        if (!taken)
            return false;
        // The handlers of the events that this sent may have taken or freed slots: find the child's again. Without one, the element goes now.
        if (childSlot = SlotOf(child); childSlot != nullptr)
            childSlot->owned = std::move(taken);
        return childSlot != nullptr;
    }

    WEFT_RMLUI_API bool ar_element_move_child(ArElement parent, ArElement child, ArElement before)
    {
        Rml::Element* parentElement = Get(parent);
        Slot* childSlot = SlotOf(child);
        Rml::Element* childElement = childSlot != nullptr ? childSlot->observer.get() : nullptr;
        if (parentElement == nullptr || childElement == nullptr)
            return false;
        if (weft::IsText(parentElement) || !CanChangeChildren(weft::Container(parentElement)))
            return false;
        if (rmlui_dynamic_cast<Rml::ElementDocument*>(childElement) != nullptr || childElement->Contains(parentElement) || IsPartOfControl(childElement))
            return false;
        Rml::Element* container = weft::Container(parentElement);
        Rml::Element* anchor = before != 0 ? Get(before) : nullptr;
        if (before != 0 && (anchor == nullptr || anchor->GetParentNode() != container))
            return false;
        if (weft::DepthOf(container) + weft::HeightOf(childElement) > weft::kMaxDomTreeDepth)
            return false;
        if (childElement == anchor)
            return true;

        Rml::ObserverPtr<Rml::Element> parentObs = parentElement->GetObserverPtr();
        Rml::ObserverPtr<Rml::Element> anchorObs = anchor != nullptr ? anchor->GetObserverPtr() : Rml::ObserverPtr<Rml::Element>{};
        Rml::ElementPtr taken;
        if (Rml::Element* old = childElement->GetParentNode())
            taken = old->RemoveChild(childElement);
        else
            taken = std::move(childSlot->owned);
        if (!taken)
            return false;

        parentElement = parentObs.get();
        if (parentElement == nullptr || taken->Contains(parentElement) || weft::DepthOf(weft::Container(parentElement)) + weft::HeightOf(taken.get()) > weft::kMaxDomTreeDepth)
        {
            if (Slot* liveSlot = SlotOf(child); liveSlot != nullptr)
                liveSlot->owned = std::move(taken);
            return false;
        }

        container = weft::Container(parentElement);
        Rml::Element* liveAnchor = anchorObs.get();
        if (liveAnchor != nullptr && liveAnchor->GetParentNode() == container)
            container->InsertBefore(std::move(taken), liveAnchor);
        else
            container->AppendChild(std::move(taken));
        return true;
    }

    WEFT_RMLUI_API bool ar_element_replace_child(ArElement parent, ArElement newChild, ArElement oldChild)
    {
        Rml::Element* parentElement = Get(parent);
        Rml::Element* oldElement = Get(oldChild);
        Rml::Element* newElement = Get(newChild);
        if (parentElement == nullptr || oldElement == nullptr || newElement == nullptr)
            return false;
        Rml::Element* container = weft::Container(parentElement);
        if (oldElement->GetParentNode() != container || IsPartOfControl(oldElement))
            return false;
        if (newElement == oldElement)
            return true;
        if (!ar_element_move_child(parent, newChild, oldChild))
            return false;
        parentElement = Get(parent);
        oldElement = Get(oldChild);
        if (parentElement != nullptr && oldElement != nullptr && oldElement->GetParentNode() == weft::Container(parentElement))
            return ar_element_remove_child(parent, oldChild);
        return true;
    }

    static Rml::ElementPtr CloneElementTree(Rml::ElementDocument* doc, Rml::Element* src, bool deep, size_t depth, uint32_t caller, size_t& remaining)
    {
        if (doc == nullptr || src == nullptr || depth > weft::kMaxDomTreeDepth || remaining == 0)
            return nullptr;
        remaining--;
        uint32_t outCode = weft::BothWriters(src->writers.code, caller);
        uint32_t outFiles = weft::BothWriters(src->writers.files, caller);
        if (auto* text = rmlui_dynamic_cast<Rml::ElementText*>(src))
        {
            weft::WriterScope scope(weft::BothWriters(outCode, outFiles));
            Rml::ElementPtr made = doc->CreateTextNode("");
            if (auto* t = rmlui_dynamic_cast<Rml::ElementText*>(made.get()))
                t->SetText(text->GetText());
            if (made)
            {
                made->writers.code = outCode;
                made->writers.files = outFiles;
            }
            return made;
        }
        if (rmlui_dynamic_cast<Rml::ElementDocument*>(src) != nullptr)
            return nullptr;

        Rml::ElementPtr made;
        {
            weft::WriterScope scope(weft::BothWriters(outCode, outFiles));
            made = doc->CreateElement(src->GetTagName());
            if (!made)
                return nullptr;
            Rml::Element* dst = made.get();
            dst->writers.code = outCode;
            dst->writers.files = outFiles;
            for (const auto& [name, value] : src->GetAttributes())
            {
                if (name == "style")
                    continue;
                Rml::String str = value.Get<Rml::String>();
                if (name == "id")
                    dst->SetId(str);
                else if (name == "class")
                    dst->SetClassNames(str);
                else
                    dst->SetAttribute(name, str);
            }
            for (const auto& [id, prop] : src->GetLocalStyleProperties())
                dst->SetProperty(id, prop);
            if (rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(src) == nullptr)
                if (auto* srcControl = rmlui_dynamic_cast<Rml::ElementFormControl*>(src))
                    if (auto* dstControl = rmlui_dynamic_cast<Rml::ElementFormControl*>(dst))
                        dstControl->SetValue(srcControl->GetValue());
        }

        if (!deep)
            return made;
        Rml::Element* srcContainer = weft::Container(src);
        Rml::Element* dstContainer = weft::Container(made.get());
        for (int i = 0; i < srcContainer->GetNumChildren(); i++)
        {
            Rml::Element* child = srcContainer->GetChild(i);
            if (IsPartOfControl(child))
                continue;
            Rml::ElementPtr childCopy = CloneElementTree(doc, child, true, depth + 1, caller, remaining);
            if (!childCopy)
                return nullptr;
            dstContainer->AppendChild(std::move(childCopy));
        }

        if (auto* srcSelect = rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(src))
            if (auto* dstSelect = rmlui_dynamic_cast<Rml::ElementFormControlSelect*>(made.get()))
            {
                weft::WriterScope scope(weft::BothWriters(outCode, outFiles));
                dstSelect->SetValue(srcSelect->GetValue());
            }
        return made;
    }

    WEFT_RMLUI_API ArElement ar_element_clone(ArElement element, bool deep)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || rmlui_dynamic_cast<Rml::ElementDocument*>(e) != nullptr)
            return 0;
        Rml::ElementDocument* doc = e->GetOwnerDocument();
        if (doc == nullptr)
            return 0;
        size_t remaining = weft::kMaxDomNodes;
        Rml::ElementPtr copy = CloneElementTree(doc, e, deep, 1, weft::CurrentWriter(), remaining);
        Rml::Element* raw = copy.get();
        return raw != nullptr ? Allocate(raw, std::move(copy)) : 0;
    }

    WEFT_RMLUI_API void ar_element_destroy(ArElement handle)
    {
        Slot* slot = SlotOf(handle);
        Rml::Element* element = slot != nullptr ? slot->observer.get() : nullptr;
        if (element == nullptr)
            return;
        if (slot->owned)
        {
            Rml::ElementPtr owned = std::move(slot->owned);
            return;
        }
        Rml::Element* parent = element->GetParentNode();
        if (parent == nullptr || IsPartOfControl(element))
            return;
        // A document is closed: its context has pointers into it, and clears them then.
        if (Rml::ElementDocument* document = IsContextRoot(parent) ? rmlui_dynamic_cast<Rml::ElementDocument*>(element) : nullptr)
            document->GetContext()->UnloadDocument(document);
        else
            parent->RemoveChild(element);
    }

    WEFT_RMLUI_API ArElement ar_element_parent(ArElement element)
    {
        Rml::Element* e = Get(element);
        return e != nullptr ? Allocate(e->GetParentNode()) : 0;
    }

    WEFT_RMLUI_API ArElement ar_element_relative(ArElement element, int32_t which)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr)
            return 0;
        if (which == 0)
        {
            if (rmlui_dynamic_cast<Rml::ElementDocument*>(e) != nullptr)
                return 0;
            Rml::Element* parent = weft::ParentOf(e);
            return parent == nullptr || weft::IsText(parent) ? 0 : Allocate(parent);
        }
        if (which == 1 || which == 2)
        {
            Rml::Element* container = weft::Container(e);
            int count = container->GetNumChildren();
            int start = which == 1 ? 0 : count - 1;
            int step = which == 1 ? 1 : -1;
            for (int i = start; i >= 0 && i < count; i += step)
            {
                Rml::Element* child = container->GetChild(i);
                if (!weft::IsText(child))
                {
                    g_lastSiblingParent = container->GetObserverPtr();
                    g_lastSiblingIndex = i;
                    return Allocate(child);
                }
            }
            return 0;
        }
        if (which == 3 || which == 4)
        {
            Rml::Element* parent = e->GetParentNode();
            if (parent == nullptr || IsPartOfControl(e) || rmlui_dynamic_cast<Rml::ElementDocument*>(e) != nullptr)
                return 0;
            int count = parent->GetNumChildren();
            int index = -1;
            if (g_lastSiblingParent.get() == parent)
            {
                if (g_lastSiblingIndex >= 0 && g_lastSiblingIndex < count && parent->GetChild(g_lastSiblingIndex) == e)
                    index = g_lastSiblingIndex;
                else if (g_lastSiblingIndex + 1 >= 0 && g_lastSiblingIndex + 1 < count && parent->GetChild(g_lastSiblingIndex + 1) == e)
                    index = g_lastSiblingIndex + 1;
                else if (g_lastSiblingIndex - 1 >= 0 && g_lastSiblingIndex - 1 < count && parent->GetChild(g_lastSiblingIndex - 1) == e)
                    index = g_lastSiblingIndex - 1;
            }
            if (index < 0)
            {
                for (int i = 0; i < count; i++)
                {
                    if (parent->GetChild(i) == e)
                    {
                        index = i;
                        break;
                    }
                }
            }
            if (index < 0)
                return 0;
            int step = which == 3 ? 1 : -1;
            for (int i = index + step; i >= 0 && i < count; i += step)
            {
                Rml::Element* sibling = parent->GetChild(i);
                if (!weft::IsText(sibling))
                {
                    g_lastSiblingParent = parent->GetObserverPtr();
                    g_lastSiblingIndex = i;
                    return Allocate(sibling);
                }
            }
            return 0;
        }
        return 0;
    }

    // Children by number: elements and texts, not the blanks between them (a page's own script sees those, as in a browser).
    static bool IsBlankText(Rml::Element* child)
    {
        auto* text = rmlui_dynamic_cast<Rml::ElementText*>(child);
        return text != nullptr && text->GetText().find_first_not_of(" \t\r\n\f") == Rml::String::npos;
    }

    WEFT_RMLUI_API int32_t ar_element_child_count(ArElement element)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr)
            return -1;
        int32_t count = 0;
        for (int i = 0; i < e->GetNumChildren(); i++)
            count += IsBlankText(e->GetChild(i)) ? 0 : 1;
        return count;
    }

    WEFT_RMLUI_API ArElement ar_element_child(ArElement element, int32_t index)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || index < 0)
            return 0;
        for (int i = 0; i < e->GetNumChildren(); i++)
        {
            if (!IsBlankText(e->GetChild(i)) && index-- == 0)
                return Allocate(e->GetChild(i));
        }
        return 0;
    }

    WEFT_RMLUI_API int32_t ar_element_children(ArElement element, ArElement* handles, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr)
            return -1;
        Rml::Element* container = weft::Container(e);
        int32_t count = 0;
        int32_t written = 0;
        for (int i = 0; i < container->GetNumChildren(); i++)
        {
            Rml::Element* child = container->GetChild(i);
            if (weft::IsText(child))
                continue;
            if (handles != nullptr && written < capacity)
                handles[written++] = Allocate(child);
            count++;
        }
        return count;
    }

    WEFT_RMLUI_API ArElement ar_element_by_id(ArElement root, const char* id)
    {
        Rml::Element* e = Get(root);
        return e != nullptr && id != nullptr && id[0] != 0 ? Allocate(weft::FindById(e, id)) : 0;
    }

    WEFT_RMLUI_API ArElement ar_element_query_selector(ArElement element, const char* selector)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || selector == nullptr || std::strlen(selector) > weft::kMaxDomSelector)
            return 0;
        if (rmlui_dynamic_cast<Rml::ElementDocument*>(e) != nullptr && e->Matches(selector))
            return Allocate(e);
        return Allocate(e->QuerySelector(selector));
    }

    WEFT_RMLUI_API int32_t ar_element_query_selector_all(ArElement element, const char* selector, ArElement* handles, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || selector == nullptr || std::strlen(selector) > weft::kMaxDomSelector)
            return -1;
        Rml::ElementList list;
        if (rmlui_dynamic_cast<Rml::ElementDocument*>(e) != nullptr && e->Matches(selector))
            list.push_back(e);
        e->QuerySelectorAll(list, selector);
        int32_t count = 0;
        int32_t written = 0;
        for (Rml::Element* match : list)
        {
            if (IsPartOfControl(match))
                continue;
            if (count >= (int32_t)weft::kMaxDomNodes)
                break;
            if (handles != nullptr && written < capacity)
                handles[written++] = Allocate(match);
            count++;
        }
        return count;
    }

    WEFT_RMLUI_API bool ar_element_matches(ArElement element, const char* selector)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || selector == nullptr || std::strlen(selector) > weft::kMaxDomSelector)
            return false;
        return e->Matches(selector);
    }

    WEFT_RMLUI_API ArElement ar_element_closest(ArElement element, const char* selector)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || selector == nullptr || std::strlen(selector) > weft::kMaxDomSelector)
            return 0;
        for (Rml::Element* cur = e; cur != nullptr && !IsContextRoot(cur); cur = weft::ParentOf(cur))
            if (cur->Matches(selector))
                return Allocate(cur);
        return 0;
    }

    WEFT_RMLUI_API bool ar_element_contains(ArElement outer, ArElement inner)
    {
        Rml::Element* o = Get(outer);
        Rml::Element* i = Get(inner);
        return o != nullptr && i != nullptr && o->Contains(i);
    }

    WEFT_RMLUI_API int32_t ar_element_tag(ArElement element, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        return e != nullptr ? CopyOut(e->GetTagName(), buffer, capacity) : -1;
    }

    WEFT_RMLUI_API int32_t ar_element_get_id(ArElement element, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        return e != nullptr ? CopyOut(e->GetId(), buffer, capacity) : -1;
    }

    WEFT_RMLUI_API bool ar_element_set_id(ArElement element, const char* id)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || id == nullptr)
            return false;
        e->SetId(id);
        return true;
    }

    WEFT_RMLUI_API int32_t ar_element_get_class_names(ArElement element, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        return e != nullptr ? CopyOut(e->GetClassNames(), buffer, capacity) : -1;
    }

    WEFT_RMLUI_API bool ar_element_set_class_names(ArElement element, const char* classNames)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || classNames == nullptr)
            return false;
        e->SetClassNames(classNames);
        return true;
    }

    WEFT_RMLUI_API bool ar_element_has_class(ArElement element, const char* name)
    {
        Rml::Element* e = Get(element);
        return e != nullptr && name != nullptr && e->IsClassSet(name);
    }

    WEFT_RMLUI_API bool ar_element_set_class(ArElement element, const char* name, bool on)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || name == nullptr || name[0] == 0)
            return false;
        e->SetClass(name, on);
        return true;
    }

    WEFT_RMLUI_API int32_t ar_element_get_attribute(ArElement element, const char* name, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || name == nullptr)
            return -1;
        Rml::Variant* value = e->GetAttribute(weft::Lower(name));
        return value != nullptr ? CopyOut(value->Get<Rml::String>(), buffer, capacity) : -1;
    }

    WEFT_RMLUI_API bool ar_element_set_attribute(ArElement element, const char* name, const char* value)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || name == nullptr || value == nullptr)
            return false;
        weft::SetAttributeOf(e, weft::Lower(name), value);
        return true;
    }

    WEFT_RMLUI_API bool ar_element_remove_attribute(ArElement element, const char* name)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || name == nullptr)
            return false;
        e->RemoveAttribute(weft::Lower(name));
        return true;
    }

    WEFT_RMLUI_API bool ar_element_has_attribute(ArElement element, const char* name)
    {
        Rml::Element* e = Get(element);
        return e != nullptr && name != nullptr && e->GetAttribute(weft::Lower(name)) != nullptr;
    }

    WEFT_RMLUI_API int32_t ar_element_get_value(ArElement element, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr)
            return -1;
        if (auto* control = rmlui_dynamic_cast<Rml::ElementFormControl*>(e))
            return CopyOut(control->GetValue(), buffer, capacity);
        if (e->GetTagName() == "option" && !e->HasAttribute("value"))
        {
            std::string text;
            weft::AppendText(e, text, weft::kMaxDomText);
            return CopyOut(text, buffer, capacity);
        }
        return CopyOut(e->GetAttribute<Rml::String>("value", ""), buffer, capacity);
    }

    WEFT_RMLUI_API bool ar_element_set_value(ArElement element, const char* value)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || value == nullptr || std::strlen(value) > weft::kMaxDomText)
            return false;
        if (auto* control = rmlui_dynamic_cast<Rml::ElementFormControl*>(e))
        {
            if (control->GetValue() != value)
                control->SetValue(value);
        }
        else
            weft::SetAttributeOf(e, "value", value);
        return true;
    }

    static std::string NormalizeStyleName(const char* name)
    {
        std::string raw(name);
        if (raw.compare(0, 2, "--") == 0)
            return raw;
        bool hasDash = false;
        bool hasLower = false;
        for (char c : raw)
        {
            hasDash |= (c == '-');
            hasLower |= (c >= 'a' && c <= 'z');
        }
        return hasDash || !hasLower ? weft::Lower(std::move(raw)) : weft::CssName(raw);
    }

    WEFT_RMLUI_API bool ar_element_set_property(ArElement element, const char* name, const char* value)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || name == nullptr || value == nullptr)
            return false;
        // CSS property names are ASCII case-insensitive, including the names that may load files.
        std::string property = NormalizeStyleName(name);
        if (property == "background" || property == "background-image" || property == "decorator" || property == "mask-image" || property == "fill-image" || property.compare(0, 2, "--") == 0)
            e->writers.TouchFiles();
        return e->SetProperty(property, value);
    }

    WEFT_RMLUI_API int32_t ar_element_get_property(ArElement element, const char* name, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || name == nullptr)
            return -1;
        const Rml::Property* property = e->GetLocalProperty(NormalizeStyleName(name));
        return CopyOut(property != nullptr ? property->ToString() : Rml::String(), buffer, capacity);
    }

    WEFT_RMLUI_API bool ar_element_remove_property(ArElement element, const char* name)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || name == nullptr)
            return false;
        e->RemoveProperty(NormalizeStyleName(name));
        return true;
    }

    WEFT_RMLUI_API int32_t ar_element_get_css_text(ArElement element, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr)
            return -1;
        std::string text;
        for (const auto& [id, property] : e->GetLocalStyleProperties())
            text += Rml::StyleSheetSpecification::GetPropertyName(id) + ": " + property.ToString() + "; ";
        return CopyOut(text, buffer, capacity);
    }

    WEFT_RMLUI_API bool ar_element_set_css_text(ArElement element, const char* css)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || css == nullptr || std::strlen(css) > weft::kMaxDomText)
            return false;
        std::vector<Rml::PropertyId> set;
        for (const auto& [id, property] : e->GetLocalStyleProperties())
            set.push_back(id);
        for (Rml::PropertyId id : set)
            e->RemoveProperty(id);
        e->RemoveAttribute("style");
        if (css[0] != 0)
            weft::SetAttributeOf(e, "style", css);
        return true;
    }

    WEFT_RMLUI_API int32_t ar_element_get_inner_html(ArElement element, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        return e != nullptr ? CopyOut(e->GetInnerRML(), buffer, capacity) : -1;
    }

    WEFT_RMLUI_API bool ar_element_set_inner_html(ArElement element, const char* html)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || html == nullptr || !CanChangeChildren(e))
            return false;
        e->SetInnerRML(html);
        return true;
    }

    WEFT_RMLUI_API int32_t ar_element_get_text_content(ArElement element, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr)
            return -1;
        std::string all;
        weft::AppendText(e, all, weft::kMaxDomText);
        return CopyOut(all, buffer, capacity);
    }

    WEFT_RMLUI_API bool ar_element_set_text_content(ArElement element, const char* text)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || text == nullptr || std::strlen(text) > weft::kMaxDomText)
            return false;
        if (auto* node = rmlui_dynamic_cast<Rml::ElementText*>(e))
        {
            node->SetText(text);
            return true;
        }
        if (!CanChangeChildren(e))
            return false;
        Rml::ObserverPtr<Rml::Element> obs = e->GetObserverPtr();
        Rml::Element* container = weft::Container(e);
        while (obs.get() == e && container->GetNumChildren() > 0)
        {
            if (!container->RemoveChild(container->GetChild(container->GetNumChildren() - 1)))
                break;
        }
        if (obs.get() != e)
            return false;
        if (text[0] != 0)
        {
            Rml::ElementDocument* doc = e->GetOwnerDocument();
            if (doc == nullptr)
                return false;
            Rml::ElementPtr made = doc->CreateTextNode("");
            if (auto* added = rmlui_dynamic_cast<Rml::ElementText*>(made.get()))
            {
                added->SetText(text);
                weft::Container(e)->AppendChild(std::move(made));
            }
        }
        return true;
    }

    WEFT_RMLUI_API bool ar_text_set(ArElement text, const char* value)
    {
        Rml::Element* e = Get(text);
        auto* node = e != nullptr ? rmlui_dynamic_cast<Rml::ElementText*>(e) : nullptr;
        if (node == nullptr || value == nullptr)
            return false;
        node->SetText(value);
        return true;
    }

    WEFT_RMLUI_API int32_t ar_text_get(ArElement text, char* buffer, int32_t capacity)
    {
        Rml::Element* e = Get(text);
        auto* node = e != nullptr ? rmlui_dynamic_cast<Rml::ElementText*>(e) : nullptr;
        return node != nullptr ? CopyOut(node->GetText(), buffer, capacity) : -1;
    }

    WEFT_RMLUI_API bool ar_element_set_pseudo_class(ArElement element, const char* name, bool on)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || name == nullptr)
            return false;
        e->SetPseudoClass(name, on);
        return true;
    }

    WEFT_RMLUI_API bool ar_element_is_pseudo_class_set(ArElement element, const char* name)
    {
        Rml::Element* e = Get(element);
        return e != nullptr && name != nullptr && e->IsPseudoClassSet(name);
    }

    WEFT_RMLUI_API bool ar_element_focus(ArElement element)
    {
        Rml::Element* e = Get(element);
        return e != nullptr && e->Focus();
    }

    WEFT_RMLUI_API void ar_element_blur(ArElement element)
    {
        if (Rml::Element* e = Get(element))
            e->Blur();
    }

    WEFT_RMLUI_API void ar_element_click(ArElement element)
    {
        if (Rml::Element* e = Get(element))
            e->Click();
    }

    static int g_dispatchDepth = 0;

    WEFT_RMLUI_API bool ar_element_dispatch_event(ArElement element, const char* type, bool bubbles, bool cancelable)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || type == nullptr || type[0] == 0 || std::strlen(type) > 64 || g_dispatchDepth >= weft::kMaxDomDispatchDepth)
            return false;
        struct DepthGuard
        {
            DepthGuard() { g_dispatchDepth++; }
            ~DepthGuard() { g_dispatchDepth--; }
        } guard;
        return e->DispatchEvent(type, Rml::Dictionary(), cancelable, bubbles);
    }

    WEFT_RMLUI_API void ar_element_scroll_into_view(ArElement element, bool alignWithTop)
    {
        if (Rml::Element* e = Get(element))
            e->ScrollIntoView(alignWithTop);
    }

    WEFT_RMLUI_API bool ar_element_get_rect(ArElement element, ArRect* rect)
    {
        Rml::Element* e = Get(element);
        if (e == nullptr || rect == nullptr)
            return false;
        Rml::Vector2f offset = e->GetAbsoluteOffset(Rml::BoxArea::Border);
        Rml::Vector2f size = e->GetBox().GetSize(Rml::BoxArea::Border);
        *rect = ArRect{ offset.x, offset.y, size.x, size.y };
        return true;
    }

    WEFT_RMLUI_API bool ar_element_is_visible(ArElement element)
    {
        Rml::Element* e = Get(element);
        return e != nullptr && e->IsVisible(true);
    }

}
