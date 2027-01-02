#include "weft_js_internal.h"

namespace weft::js::detail
{
    // ---- Text ----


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


} // namespace weft::js::detail
