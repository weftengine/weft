#include "weft_css_internal.h"

namespace weft::css::detail
{
        Ids g_ids;

        class BackgroundInstancer;
        std::unique_ptr<BackgroundInstancer> g_background;

        // ---- Declarations ----

        bool Set(const PropertySpecification& specification, PropertyDictionary& into, PropertyId id, const std::string& value)
        {
            return specification.ParsePropertyDeclaration(into, id, value);
        }

        void SetText(PropertyDictionary& into, PropertyId id, std::string text) { into.SetProperty(id, Property(Rml::String(std::move(text)), Unit::STRING)); }

        void SetMarker(PropertyDictionary& into, PropertyId id, const char* marker) { into.SetProperty(id, Property(Rml::String(marker), Unit::UNKNOWN)); }

        void SetStyle(PropertyDictionary& into, int side, BorderStyle style) { into.SetProperty(g_ids.style[side], Property((int)style, Unit::KEYWORD)); }

        bool IsStyleWord(const std::string& word, BorderStyle& style)
        {
            if (word == "none" || word == "hidden")
                style = kNone;
            else if (word == "solid")
                style = kSolid;
            else if (word == "dashed" || word == "dotted" || word == "double" || word == "groove" || word == "ridge" || word == "inset" || word == "outset")
            {
                Warn("borders are drawn solid: '" + word + "' is not supported");
                style = kSolid;
            }
            else
                return false;
            return true;
        }

        std::string WidthWord(const std::string& word) { return word == "thin" ? "1px" : word == "medium" ? "3px" : word == "thick" ? "5px" : word; }

        bool ReadBorder(const PropertySpecification& specification, const std::string& value, Border& border)
        {
            for (const std::string& word : Split(value, ' '))
            {
                const std::string lower = Lowered(word);
                BorderStyle style;
                PropertyDictionary probe;
                if (IsStyleWord(lower, style))
                {
                    if (border.hasStyle)
                        return false;
                    border.hasStyle = true;
                    border.style = style;
                }
                else if (IsColour(word))
                {
                    if (border.hasColour)
                        return false;
                    border.hasColour = true;
                    border.colour = word;
                }
                else if (Set(specification, probe, PropertyId::BorderTopWidth, WidthWord(lower)))
                {
                    if (border.hasWidth)
                        return false;
                    border.hasWidth = true;
                    border.width = WidthWord(lower);
                }
                else
                    return false;
            }

            return border.hasStyle || border.hasWidth || border.hasColour;
        }

        bool SetColour(const PropertySpecification& specification, PropertyDictionary& into, PropertyId id, const std::string& value)
        {
            if (Lowered(value) == "currentcolor")
            {
                SetMarker(into, id, "currentcolor");
                return true;
            }

            return Set(specification, into, id, value);
        }

        bool SetBorder(const PropertySpecification& specification, PropertyDictionary& into, int side, const Border& border)
        {
            if (border.hasStyle)
            {
                // As CSS: what the shorthand does not say is medium, and the colour of the text.
                SetStyle(into, side, border.style);
                return Set(specification, into, kBorderWidths[side], border.hasWidth ? border.width : "3px")
                    && SetColour(specification, into, kBorderColours[side], border.hasColour ? border.colour : "currentcolor");
            }

            // Without a style word, as RmlUi writes borders: what is given, and it is drawn.
            SetStyle(into, side, kAuto);
            if (border.hasWidth && !Set(specification, into, kBorderWidths[side], border.width))
                return false;
            return !border.hasColour || SetColour(specification, into, kBorderColours[side], border.colour);
        }

        // The one to four values of top, right, bottom and left.
        bool Box(const std::vector<std::string>& values, const std::function<bool(int, const std::string&)>& side)
        {
            if (values.empty() || values.size() > 4)
                return false;
            const size_t index[4] = {0, values.size() > 1 ? 1u : 0u, values.size() > 2 ? 2u : 0u, values.size() > 3 ? 3u : values.size() > 1 ? 1u : 0u};
            for (int i = 0; i < 4; i++)
                if (!side(i, values[index[i]]))
                    return false;
            return true;
        }

        // ---- background ----

        bool IsGradient(const std::string& layer)
        {
            const std::string lower = Lowered(layer);
            for (const char* name : {"linear-gradient(", "radial-gradient(", "conic-gradient(", "repeating-linear-gradient(", "repeating-radial-gradient(",
                     "repeating-conic-gradient(", "horizontal-gradient(", "vertical-gradient("})
                if (StartsWith(lower, name))
                    return EndsWith(lower, ")");
            return false;
        }

        bool Address(const std::string& layer, std::string& address)
        {
            if (!StartsWith(Lowered(layer), "url(") || !EndsWith(layer, ")"))
                return false;
            std::string_view inside = Trim(std::string_view(layer).substr(4, layer.size() - 5));
            if (inside.size() >= 2 && (inside.front() == '"' || inside.front() == '\'') && inside.back() == inside.front())
                inside = inside.substr(1, inside.size() - 2);
            address = Unescaped(inside);
            return !address.empty();
        }

        bool IsImage(const std::string& layer)
        {
            std::string address;
            if (Lowered(layer) == "none" || IsGradient(layer))
                return true;
            if (!Address(layer, address))
                return false;
            if (StartsWith(Lowered(address), "data:"))
                Warn("data: addresses of images are not supported");
            return true;
        }

        bool Length(const std::string& text, Rml::NumericValue& value)
        {
            double number = 0;
            std::string unit;
            if (!ParseNumber(text, number, unit))
                return false;
            Unit parsedUnit = Unit::UNKNOWN;
            if (unit.empty() && number == 0)
                value = {0, Unit::PX};
            else if (weft::css_tokens::LookupLengthUnit(unit, parsedUnit))
                value = {(float)number, parsedUnit};
            else
                return false;
            return true;
        }

        // "left 10px top 20%", "center", "25% 75%", "bottom right".
        bool Position(const std::string& text, Offset& x, Offset& y)
        {
            const std::vector<std::string> words = Split(Lowered(text), ' ');
            if (words.empty() || words.size() > 4)
                return false;
            Offset offsets[2];
            bool set[2] = {false, false};
            std::vector<Offset> plain; // lengths and "center", which take the axis that is left
            const bool keywords = words.size() > 2;
            for (size_t i = 0; i < words.size(); i++)
            {
                const std::string& word = words[i];
                const int axis = word == "left" || word == "right" ? 0 : word == "top" || word == "bottom" ? 1 : -1;
                Rml::NumericValue length;
                if (axis >= 0)
                {
                    if (set[axis])
                        return false;
                    set[axis] = true;
                    const bool end = word == "right" || word == "bottom";
                    offsets[axis].percent = end ? 100.f : 0.f;
                    // With three or four values a length belongs to the edge before it.
                    if (keywords && i + 1 < words.size() && Length(words[i + 1], length))
                    {
                        if (length.unit == Unit::PERCENT)
                            offsets[axis].percent = end ? 100 - length.number : length.number;
                        else
                        {
                            offsets[axis].length = length;
                            if (end)
                                offsets[axis].length.number = -length.number;
                        }

                        i++;
                    }
                }
                else if (word == "center")
                    plain.push_back({50, {0, Unit::PX}});
                else if (!keywords && Length(word, length))
                    plain.push_back(length.unit == Unit::PERCENT ? Offset{length.number, {0, Unit::PX}} : Offset{0, length});
                else
                    return false;
            }

            size_t next = 0;
            for (int axis = 0; axis < 2; axis++)
                if (!set[axis])
                    offsets[axis] = next < plain.size() ? plain[next++] : Offset{50, {0, Unit::PX}};

            if (next < plain.size())
                return false;
            x = offsets[0];
            y = offsets[1];
            return true;
        }

        bool LengthOrCalc(const std::string& text, Rml::NumericValue& value, weft::calc::ExprPtr& calc)
        {
            calc.reset();
            std::string prepared;
            if (!Prepare(text, prepared, &calc))
                return false;
            if (calc)
                return true;
            return Length(prepared, value);
        }

        bool ReadSize(const std::string& text, Size& size)
        {
            const std::vector<std::string> words = Split(Lowered(text), ' ');
            size = {};
            if (words.size() == 1 && (words[0] == "cover" || words[0] == "contain"))
            {
                size.mode = words[0] == "cover" ? Size::Cover : Size::Contain;
                return true;
            }

            if (words.empty() || words.size() > 2)
                return false;
            for (size_t i = 0; i < words.size(); i++)
            {
                size.automatic[i] = words[i] == "auto";
                if (!size.automatic[i] && (!LengthOrCalc(words[i], size.length[i], size.calc[i]) || (!size.calc[i] && size.length[i].number < 0)))
                    return false;
            }

            return true;
        }

        bool Repeat(const std::string& text, bool& x, bool& y)
        {
            const std::vector<std::string> words = Split(Lowered(text), ' ');
            if (words.size() == 1 && words[0] == "repeat-x")
                x = true, y = false;
            else if (words.size() == 1 && words[0] == "repeat-y")
                x = false, y = true;
            else if (words.empty() || words.size() > 2)
                return false;
            else
            {
                bool each[2] = {true, true};
                for (size_t i = 0; i < words.size(); i++)
                {
                    if (words[i] == "space" || words[i] == "round")
                        Warn("background-repeat '" + words[i] + "' is not supported: the image repeats");
                    else if (words[i] == "no-repeat")
                        each[i] = false;
                    else if (words[i] != "repeat")
                        return false;
                }

                x = each[0];
                y = words.size() == 1 ? each[0] : each[1];
            }

            return true;
        }

        bool ValidList(const std::string& value, const std::function<bool(const std::string&)>& valid)
        {
            const std::vector<std::string> items = Split(value, ',');
            return !items.empty() && items.size() <= kMaxListItems && std::all_of(items.begin(), items.end(), valid);
        }

        std::string Joined(const std::vector<std::string>& items, const char* between)
        {
            std::string result;
            for (const std::string& item : items)
                result += (result.empty() ? "" : between) + item;
            return result;
        }

        bool Background(const PropertySpecification& specification, PropertyDictionary& into, const std::string& value)
        {
            const std::vector<std::string> layers = Split(value, ',');
            if (layers.empty() || layers.size() > kMaxListItems)
                return false;
            std::string colour = "transparent";
            std::vector<std::string> images, positions, sizes, repeats;
            bool anyImage = false, saysNone = false;
            for (size_t l = 0; l < layers.size(); l++)
            {
                std::string image, position, size, repeat;
                bool afterSlash = false, hasColour = false;
                int sizeWords = 0;
                // A '/' may stand without spaces around it.
                std::vector<std::string> words;
                for (const std::string& word : Split(layers[l], ' '))
                {
                    const std::vector<std::string> sides = Split(word, '/');
                    for (size_t i = 0; i < sides.size(); i++)
                    {
                        if (i > 0)
                            words.emplace_back("/");
                        if (!sides[i].empty())
                            words.push_back(sides[i]);
                    }
                }

                if (words.empty())
                    return false;
                for (const std::string& word : words)
                {
                    const std::string lower = Lowered(word);
                    Rml::NumericValue length;
                    weft::calc::ExprPtr calc;
                    if (afterSlash && sizeWords < 2 && (lower == "auto" || lower == "cover" || lower == "contain" || LengthOrCalc(lower, length, calc)))
                        size += (sizeWords++ == 0 ? "" : " ") + lower;
                    else if (word == "/")
                    {
                        if (position.empty() || afterSlash)
                            return false;
                        afterSlash = true;
                    }
                    else if (lower == "none" || IsGradient(word) || StartsWith(lower, "url("))
                    {
                        if (!IsImage(word) || !image.empty())
                            return false;
                        image = lower == "none" ? "none" : word;
                        saysNone = saysNone || lower == "none";
                        anyImage = anyImage || lower != "none";
                    }
                    else if (lower == "repeat" || lower == "no-repeat" || lower == "repeat-x" || lower == "repeat-y" || lower == "space" || lower == "round")
                        repeat += (repeat.empty() ? "" : " ") + lower;
                    else if (lower == "left" || lower == "right" || lower == "top" || lower == "bottom" || lower == "center" || Length(lower, length))
                        position += (position.empty() ? "" : " ") + lower;
                    else if (lower == "scroll" || lower == "padding-box")
                        continue;
                    else if (lower == "fixed" || lower == "local" || lower == "border-box" || lower == "content-box")
                        Warn("background '" + lower + "' is not supported");
                    else if (IsColour(word) && !hasColour && l + 1 == layers.size())
                    {
                        hasColour = true;
                        colour = word;
                    }
                    else
                        return false;
                }

                Offset x, y;
                Size read;
                bool repeatX = true, repeatY = true;
                if ((!position.empty() && !Position(position, x, y)) || (afterSlash && !ReadSize(size, read)) || (!repeat.empty() && !Repeat(repeat, repeatX, repeatY)))
                    return false;
                if (IsGradient(image) && (!position.empty() || afterSlash || !repeat.empty()))
                    Warn("the position, size and repeat of a gradient are not supported");
                images.push_back(image.empty() ? "none" : image);
                positions.push_back(position.empty() ? "0% 0%" : position);
                sizes.push_back(size.empty() ? "auto" : size);
                repeats.push_back(repeat.empty() ? "repeat" : repeat);
            }

            if (!SetColour(specification, into, PropertyId::BackgroundColor, colour))
                return false;
            // An empty list takes away the images of background-image, and leaves what `decorator` says; "none" takes that away too.
            SetText(into, g_ids.image, anyImage ? Joined(images, ", ") : saysNone ? "none" : "");
            SetText(into, g_ids.position, Joined(positions, ", "));
            SetText(into, g_ids.size, Joined(sizes, ", "));
            SetText(into, g_ids.repeat, Joined(repeats, ", "));
            return true;
        }

        // ---- font ----

        std::string Unquoted(const std::string& name)
        {
            return Unescaped(name.size() >= 2 && (name.front() == '"' || name.front() == '\'') && name.back() == name.front()
                    ? std::string_view(name).substr(1, name.size() - 2)
                    : std::string_view(name));
        }

        std::string Families(const std::string& value)
        {
            std::vector<std::string> names = Split(value, ',');
            for (std::string& name : names)
                name = Unquoted(name);
            return Joined(names, ", ");
        }

        std::string FontSizeWord(const std::string& word)
        {
            static const std::unordered_map<std::string, std::string> kSizes = {{"xx-small", "9px"}, {"x-small", "10px"}, {"small", "13px"}, {"medium", "16px"},
                {"large", "18px"}, {"x-large", "24px"}, {"xx-large", "32px"}, {"smaller", "0.8333em"}, {"larger", "1.2em"}};
            const auto found = kSizes.find(Lowered(word));
            return found != kSizes.end() ? found->second : word;
        }

        bool Font(const PropertySpecification& specification, PropertyDictionary& into, const std::string& value)
        {
            std::string style = "normal", weight = "normal", size, height = "normal";
            size_t at = 0;
            auto word = [&]() {
                while (at < value.size() && IsSpace(value[at]))
                    at++;
                const size_t start = at;
                int depth = 0;
                while (at < value.size() && (depth > 0 || (!IsSpace(value[at]) && value[at] != '/')))
                {
                    depth += value[at] == '(' ? 1 : value[at] == ')' ? -1 : 0;
                    at++;
                }

                return value.substr(start, at - start);
            };

            while (at < value.size() && size.empty())
            {
                const std::string next = word();
                if (next.empty())
                    break;
                const std::string lower = Lowered(next);
                double number = 0;
                std::string unit;
                if (lower == "normal")
                    continue;
                if (lower == "italic" || lower == "oblique")
                    style = "italic";
                else if (lower == "bold" || lower == "bolder" || lower == "lighter" || (ParseNumber(lower, number, unit) && unit.empty() && number >= 1 && number <= 1000))
                    weight = lower;
                else if (lower == "small-caps")
                    Warn("small-caps is not supported");
                else if (lower.find("condensed") != std::string::npos || lower.find("expanded") != std::string::npos)
                    continue;
                else
                    size = FontSizeWord(next);
            }

            if (size.empty())
                return false;
            while (at < value.size() && IsSpace(value[at]))
                at++;
            if (at < value.size() && value[at] == '/')
            {
                at++;
                height = word();
            }

            const std::string families(Trim(std::string_view(value).substr(std::min(at, value.size()))));
            if (families.empty())
                return false;
            SetText(into, PropertyId::FontFamily, Families(families));
            return Set(specification, into, PropertyId::FontStyle, style) && Set(specification, into, PropertyId::FontWeight, weight)
                && Set(specification, into, PropertyId::FontSize, size) && Set(specification, into, PropertyId::LineHeight, Lowered(height) == "normal" ? "1.2" : height);
        }

        // ---- One declaration ----

        std::vector<PropertyId> TransitionLonghands() { return {g_ids.transitionProperty, g_ids.transitionDuration, g_ids.transitionDelay, g_ids.transitionTiming}; }

        std::vector<PropertyId> AnimationLonghands()
        {
            return {g_ids.animationName, g_ids.animationDuration, g_ids.animationDelay, g_ids.animationTiming, g_ids.animationCount, g_ids.animationDirection,
                g_ids.animationPlay, g_ids.animationFill};
        }

        bool Unsupported(const std::string& what)
        {
            Warn(what);
            return false;
        }

        bool Longhand(Declaration& d, PropertyId id, const std::string& value, const std::function<bool(const std::string&)>& valid)
        {
            if (value.find("var(") != std::string::npos)
                return Set(d.specification, d.out, id, value);
            if (!ValidList(value, valid))
                return false;
            SetText(d.out, id, value);
            return true;
        }

        // What CSS starts a longhand with, where "not set" is not the same: a longhand that is not set leaves the shorthand's value.
        const char* InitialText(PropertyId id)
        {
            for (const LonghandSpec& spec : kLonghands)
                if (g_ids.*(spec.field) == id)
                    return spec.initial;
            return nullptr;
        }

        // initial, inherit, unset and revert.
        bool Wide(Declaration& d, const std::string& name, const std::string& keyword)
        {
            std::vector<PropertyId> ids;
            const PropertyId property = Rml::StyleSheetSpecification::GetPropertyId(name);
            if (property != PropertyId::Invalid)
                ids.push_back(property);
            else
            {
                const ShorthandId shorthand = Rml::StyleSheetSpecification::GetShorthandId(name);
                if (shorthand == ShorthandId::Invalid)
                    return false;
                for (PropertyId id : Rml::StyleSheetSpecification::GetShorthandUnderlyingProperties(shorthand))
                    ids.push_back(id);
            }

            for (PropertyId id : ids)
            {
                const Rml::PropertyDefinition* definition = Rml::StyleSheetSpecification::GetProperty(id);
                if (definition == nullptr)
                    return false;
                if (ReadKeyword(id, keyword) == Keyword::Inherit)
                    SetMarker(d.out, id, "inherit");
                else
                    d.out.SetProperty(id, Initial(id));
            }

            return true;
        }

        std::vector<PropertyId> ResetsOf(const std::string& name, const std::string& value)
        {
            if (name == "transition")
                return TransitionLonghands();
            if (name == "animation")
                return AnimationLonghands();
            if (name == "decorator")
                return {g_ids.image, g_ids.position, g_ids.size, g_ids.repeat};
            if (name == "background-image")
                return {PropertyId::Decorator};
            // Only a colour leaves a `decorator` before it.
            if (name == "background")
            {
                const std::string lower = Lowered(UnescapedNames(value));
                if (lower.find("none") != std::string::npos || lower.find("url(") != std::string::npos || lower.find("gradient(") != std::string::npos ||
                    lower.find("var(") != std::string::npos)
                    return {PropertyId::Decorator};
            }

            return {};
        }

        bool Declared(Declaration& d, const std::string& name, const std::string& value)
        {
            const PropertySpecification& specification = d.specification;
            const std::string lower = Lowered(value);

            // What browsers ignore without a word, and what has nothing to do here.
            if (StartsWith(name, "-webkit-") || StartsWith(name, "-moz-") || StartsWith(name, "-ms-") || StartsWith(name, "-o-"))
                return true;
            if (name == "list-style" || name == "list-style-type")
                return lower == "none" || Unsupported("list markers are not drawn");
            // A word too long for its line is broken: what `word-break: break-word` does here.
            if (name == "overflow-wrap" || name == "word-wrap")
            {
                if (lower == "normal")
                    return true;
                if (lower != "break-word" && lower != "anywhere")
                    return false;
                const Property* breaking = d.out.GetProperty(PropertyId::WordBreak);
                if (breaking != nullptr && breaking->Get<int>() == static_cast<int>(Rml::Style::WordBreak::BreakAll))
                    return true;
                return specification.ParsePropertyDeclaration(d.out, "word-break", "break-word");
            }
            if (name == "user-select")
                return lower == "none" || lower == "auto" || Unsupported("only text fields have text that can be selected");
            if (name == "outline" || name == "outline-style")
            {
                const std::vector<std::string> words = Split(lower, ' ');
                return lower == "0" || std::find(words.begin(), words.end(), "none") != words.end() || Unsupported("outline is not supported");
            }
            if (name == "outline-width" || name == "outline-color" || name == "outline-offset")
                return Unsupported("outline is not supported");

            if (value.empty())
                return false;
            d.resets = ResetsOf(name, value);
            if (lower == "initial" || lower == "inherit" || lower == "unset" || lower == "revert")
                return Wide(d, name, lower);

            const bool variables = value.find("var(") != std::string::npos;

            if (name == "transition" || name == "animation" || name == "decorator")
                return specification.ParsePropertyDeclaration(d.out, name, value);

            auto time = [](const std::string& item) {
                float seconds = 0;
                return Time(item, seconds) && seconds >= 0;
            };
            auto delay = [](const std::string& item) {
                float seconds = 0;
                if (!Time(item, seconds))
                    return false;
                CheckDelay(seconds);
                return true;
            };
            auto easing = [](const std::string& item) {
                Rml::Tween tween;
                return Easing(item, tween);
            };
            auto oneOf = [](std::initializer_list<const char*> words, const std::string& item) {
                return std::any_of(words.begin(), words.end(), [&](const char* word) { return Lowered(item) == word; });
            };
            if (name == "transition-property")
                return Longhand(d, g_ids.transitionProperty, value, [](const std::string& item) {
                    Rml::PropertyIdSet ids;
                    if (Lowered(item) != "none" && Lowered(item) != "all" && !PropertyIds(item, ids))
                        Warn("there is no transition of '" + item + "'");
                    return !item.empty();
                });
            if (name == "transition-duration")
                return Longhand(d, g_ids.transitionDuration, value, time);
            if (name == "transition-delay")
                return Longhand(d, g_ids.transitionDelay, value, delay);
            if (name == "transition-timing-function")
                return Longhand(d, g_ids.transitionTiming, value, easing);
            if (name == "animation-name")
                return Longhand(d, g_ids.animationName, value, [](const std::string& item) { return Split(item, ' ').size() == 1; });
            if (name == "animation-duration")
                return Longhand(d, g_ids.animationDuration, value, time);
            if (name == "animation-delay")
                return Longhand(d, g_ids.animationDelay, value, delay);
            if (name == "animation-timing-function")
                return Longhand(d, g_ids.animationTiming, value, easing);
            if (name == "animation-iteration-count")
                return Longhand(d, g_ids.animationCount, value, [](const std::string& item) {
                    double number = 0;
                    std::string unit;
                    return Lowered(item) == "infinite" || (ParseNumber(item, number, unit) && unit.empty() && number >= 0);
                });
            if (name == "animation-direction")
                return Longhand(d, g_ids.animationDirection, value, [&](const std::string& item) {
                    if (oneOf({"reverse", "alternate-reverse"}, item))
                        Warn("animation-direction '" + item + "' is not supported");
                    return oneOf({"normal", "alternate", "reverse", "alternate-reverse"}, item);
                });
            if (name == "animation-play-state")
                return Longhand(d, g_ids.animationPlay, value, [&](const std::string& item) { return oneOf({"running", "paused"}, item); });
            if (name == "animation-fill-mode")
                return Longhand(d, g_ids.animationFill, value, [&](const std::string& item) {
                    if (oneOf({"forwards", "both"}, item))
                        Warn("an animation does not keep its last frame: animation-fill-mode '" + item + "' is not supported");
                    return oneOf({"none", "backwards", "forwards", "both"}, item);
                });

            if (name == "background")
                return variables ? specification.ParsePropertyDeclaration(d.out, name, value) : Background(specification, d.out, value);
            if (name == "background-image")
                return Longhand(d, g_ids.image, value, IsImage);
            if (name == "background-position")
                return Longhand(d, g_ids.position, value, [](const std::string& item) {
                    Offset x, y;
                    return Position(item, x, y);
                });
            if (name == "background-size")
                return Longhand(d, g_ids.size, value, [](const std::string& item) {
                    Size size;
                    return ReadSize(item, size);
                });
            if (name == "background-repeat")
                return Longhand(d, g_ids.repeat, value, [](const std::string& item) {
                    bool x, y;
                    return Repeat(item, x, y);
                });
            if (lower == "currentcolor")
            {
                if (name == "color")
                    return Wide(d, name, "inherit");
                const PropertyId id = Rml::StyleSheetSpecification::GetPropertyId(name);
                if (IsBorderColour(id) || id == PropertyId::BackgroundColor || id == PropertyId::ImageColor || id == PropertyId::CaretColor)
                    return SetColour(specification, d.out, id, value);
            }

            if (name == "font-family" && !variables)
            {
                const std::string families = Families(value);
                if (families.empty())
                    return false;
                SetText(d.out, PropertyId::FontFamily, families);
                return true;
            }
            if (name == "font-size")
                return specification.ParsePropertyDeclaration(d.out, name, FontSizeWord(value));
            if (name == "line-height" && lower == "normal")
                return specification.ParsePropertyDeclaration(d.out, name, "1.2");
            if (name == "font" && !variables)
                return Font(specification, d.out, value) || specification.ParsePropertyDeclaration(d.out, name, value);
            if (!variables && name != "border-width" && StartsWith(name, "border-") && EndsWith(name, "-width"))
                return specification.ParsePropertyDeclaration(d.out, name, WidthWord(lower));
            for (int side = 0; side < 4 && !variables; side++)
            {
                if (name == std::string("border-") + kSides[side] + "-style")
                {
                    BorderStyle style;
                    if (!IsStyleWord(lower, style))
                        return false;
                    SetStyle(d.out, side, style);
                    return true;
                }
            }

            // Ours as well when var() is substituted: ParseShorthandDeclaration asks DeclareShorthand.
            if (const int gridResult = weft::grid::DeclareProperty(specification, d.out, name, value); gridResult >= 0)
                return gridResult > 0;
            return specification.ParsePropertyDeclaration(d.out, name, value);
        }

        // ---- The decorator of background-image ----

        class BackgroundImage final : public Rml::Decorator
        {
        public:
            Size size;
            Offset position[2];
            bool repeat[2] = {true, true};

            bool Initialise(Rml::Texture texture) { return AddTexture(texture) >= 0; }

            Rml::DecoratorDataHandle GenerateElementData(Rml::Element* element, Rml::BoxArea area) const override
            {
                Rml::RenderManager* render = element->GetRenderManager();
                if (render == nullptr)
                    return INVALID_DECORATORDATAHANDLE;
                const Rml::RenderBox box = element->GetRenderBox(area);
                const Rml::Vector2f offset = box.GetFillOffset(), surface = box.GetFillSize();
                const Rml::Vector2f natural = Rml::Vector2f(GetTexture().GetDimensions()) * Rml::ElementUtilities::GetDensityIndependentPixelRatio(element);
                if (natural.x <= 0 || natural.y <= 0)
                    return INVALID_DECORATORDATAHANDLE;
                Rml::Vector2f tile = natural;
                if (size.mode != Size::Sized)
                {
                    const float x = surface.x / natural.x, y = surface.y / natural.y;
                    tile = natural * (size.mode == Size::Cover ? std::max(x, y) : std::min(x, y));
                }
                else
                {
                    for (int i = 0; i < 2; i++)
                        if (!size.automatic[i])
                            tile[i] = size.calc[i] ? std::max(0.f, element->GetStyle()->ResolveCalc(size.calc[i].get(), surface[i]))
                                                   : std::max(0.f, element->ResolveNumericValue(size.length[i], surface[i]));
                    // One side alone keeps the shape of the image.
                    for (int i = 0; i < 2; i++)
                        if (size.automatic[i] && !size.automatic[1 - i])
                            tile[i] = natural[i] * tile[1 - i] / natural[1 - i];
                }

                Rml::Mesh mesh;
                Rml::Vector2f from, to, first, last;
                bool empty = false;
                for (int i = 0; i < 2 && !empty; i++)
                {
                    if (tile[i] <= 0 || surface[i] <= 0)
                    {
                        empty = true;
                        break;
                    }

                    const float at = (surface[i] - tile[i]) * position[i].percent * 0.01f + element->ResolveNumericValue(position[i].length, surface[i]);
                    from[i] = repeat[i] ? 0.f : std::max(at, 0.f);
                    to[i] = repeat[i] ? surface[i] : std::min(at + tile[i], surface[i]);
                    empty = to[i] <= from[i];
                    // The sampler repeats: texture coordinates past 1 are the next tile.
                    first[i] = (from[i] - at) / tile[i];
                    last[i] = (to[i] - at) / tile[i];
                }

                const Rml::ComputedValues& computed = element->GetComputedValues();
                if (!empty)
                    Rml::MeshUtilities::GenerateQuad(mesh, offset + from, to - from, computed.image_color().ToPremultiplied(computed.opacity()), first, last);
                return reinterpret_cast<Rml::DecoratorDataHandle>(new Rml::Geometry(render->MakeGeometry(std::move(mesh))));
            }

            void ReleaseElementData(Rml::DecoratorDataHandle data) const override { delete reinterpret_cast<Rml::Geometry*>(data); }

            void RenderElement(Rml::Element* element, Rml::DecoratorDataHandle data) const override
            {
                reinterpret_cast<Rml::Geometry*>(data)->Render(element->GetAbsoluteOffset(Rml::BoxArea::Border), GetTexture());
            }
        };

        class BackgroundInstancer final : public Rml::DecoratorInstancer
        {
        public:
            PropertyId source, size, position, repeat;

            BackgroundInstancer()
            {
                source = RegisterProperty("src", "").AddParser("string").GetId();
                size = RegisterProperty("size", "auto").AddParser("string").GetId();
                position = RegisterProperty("position", "0% 0%").AddParser("string").GetId();
                repeat = RegisterProperty("repeat", "repeat").AddParser("string").GetId();
            }

            Rml::SharedPtr<Rml::Decorator> InstanceDecorator(const Rml::String& /*name*/, const PropertyDictionary& properties,
                const Rml::DecoratorInstancerInterface& interface_) override
            {
                auto text = [&](PropertyId id) {
                    const Property* property = properties.GetProperty(id);
                    return property != nullptr ? property->Get<Rml::String>() : Rml::String();
                };
                auto decorator = Rml::MakeShared<BackgroundImage>();
                ReadSize(text(size), decorator->size);
                Position(text(position), decorator->position[0], decorator->position[1]);
                Repeat(text(repeat), decorator->repeat[0], decorator->repeat[1]);
                const Rml::Texture texture = interface_.GetTexture(text(source));
                if (!texture || !decorator->Initialise(texture))
                    return nullptr;
                return decorator;
            }
        };


        Rml::DecoratorInstancer* GetBackgroundInstancer()
        {
            if (g_background == nullptr)
                g_background = std::make_unique<BackgroundInstancer>();
            return g_background.get();
        }
        void ResetBackgroundInstancer() { g_background.reset(); }
        void AddBackgroundLayer(Rml::DecoratorDeclarationList& declarations, const std::string& address, const std::string& size, const std::string& position, const std::string& repeat)
        {
            GetBackgroundInstancer();
            PropertyDictionary properties;
            SetText(properties, g_background->source, address);
            SetText(properties, g_background->size, size);
            SetText(properties, g_background->position, position);
            SetText(properties, g_background->repeat, repeat);
            declarations.list.push_back({"weft-background", g_background.get(), std::move(properties), Rml::BoxArea::Auto});
        }
} // namespace weft::css::detail
