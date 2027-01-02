#include "weft_js_internal.h"

namespace weft::js::detail
{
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


} // namespace weft::js::detail
