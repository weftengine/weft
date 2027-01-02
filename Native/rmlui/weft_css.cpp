#include "weft_css_internal.h"

namespace weft::css
{
    using namespace detail;


    // ---- Warnings ----

    Place::Place(const std::string& file, int line) : previousFile(std::move(g_place.file)), previousLine(g_place.line)
    {
        g_place.file = file;
        g_place.line = line;
    }

    Place::~Place()
    {
        g_place.file = std::move(previousFile);
        g_place.line = previousLine;
    }

    void Warn(const std::string& message)
    {
        g_place.warned = true;
        // Callers may use an element tag as the source name. Bound it before retaining the key or logging it.
        const std::string file = g_place.file.substr(0, 128);
        std::string text = file;
        if (g_place.line > 0)
            text += ':' + std::to_string(g_place.line);
        std::string said = message.substr(0, kMaxWarningBytes);
        // No half of a UTF-8 character at the end.
        while (said.size() < message.size() && !said.empty() && ((unsigned char)message[said.size()] & 0xC0) == 0x80)
            said.pop_back();
        text += text.empty() ? said : ": " + said;

        std::string sheet = std::to_string(CurrentWriter()) + ' ' + file;
        if (g_warnings.size() >= kMaxWarnedSheets && g_warnings.find(sheet) == g_warnings.end())
            sheet = "<additional warning sources>";
        std::unordered_set<size_t>& logged = g_warnings[sheet];
        if (logged.find(std::hash<std::string>{}(text)) != logged.end())
            return;
        if (logged.size() >= kMaxWarningsPerSheet)
        {
            const std::string summary = (file.empty() ? std::string() : file + ": ") + "more of the warnings are not logged";
            if (!logged.insert(std::hash<std::string>{}(summary)).second)
                return;
            text = summary;
        }
        else
        {
            logged.insert(std::hash<std::string>{}(text));
        }

        if (text.size() > kMaxWarningBytes)
            text.resize(kMaxWarningBytes);
        Rml::Log::Message(Rml::Log::LT_WARNING, "%s", text.c_str());
    }

    // ---- Style sheet text ----

    std::string Clean(const std::string& text, const std::string& file, int firstLine)
    {
        if (text.size() > kMaxSheetBytes)
        {
            Place place(file, 0);
            Warn("the style sheet is larger than 2 MiB and is not read");
            return std::string();
        }

        return RunCleanerSheet(text, file, firstLine);
    }

    std::string CleanDeclarations(const std::string& text, const std::string& file)
    {
        if (text.size() > kMaxDeclarationBytes)
        {
            Place place(file, 0);
            Warn("the style is larger than 64 KiB and is not read");
            return std::string();
        }

        return RunCleanerDeclarations(text, file);
    }

    void ReadBlock(const std::string& text, size_t& position, int& line, const std::string& file, const std::function<bool(const std::string&, const std::string&)>& declare)
    {
        std::string declaration;
        bool blank = true;
        int first = line;
        auto submit = [&] {
            const std::string_view trimmed = Trim(declaration);
            if (!trimmed.empty())
            {
                const size_t colon = trimmed.find(':');
                const std::string name = Unescaped(Trim(trimmed.substr(0, colon)));
                const std::string value(colon == std::string_view::npos ? std::string_view() : Trim(trimmed.substr(colon + 1)));
                Place place(file, first);
                g_place.warned = false;
                if (colon == std::string_view::npos || name.empty())
                    Warn("'" + std::string(trimmed.substr(0, 80)) + "' is no declaration");
                else if (!declare(name, value) && !g_place.warned)
                    Warn("'" + name.substr(0, 80) + ": " + value.substr(0, 200) + "' is not understood");
            }

            declaration.clear();
            blank = true;
        };

        while (position < text.size())
        {
            const char c = text[position++];
            if (c == kClose)
                break;
            if (c == kEnd)
            {
                submit();
                continue;
            }

            if (blank && !IsSpace(c))
            {
                blank = false;
                first = line;
            }

            if (c == '\n')
                line++;
            declaration += c;
        }

        submit();
    }

    // ---- Selectors ----

    int Specificity(const std::string& selectors)
    {
        if (selectors.size() > kMaxSelectorBytes)
            return 0;
        long long most = 0;
        for (const std::string& selector : Split(selectors, ','))
            most = std::max(most, Weigh(UnescapedNames(selector), false));
        return (int)most;
    }

    std::vector<Selector> ReadSelector(const std::string& selector)
    {
        std::vector<Selector> result;
        const std::string read = UnescapedNames(selector);
        const std::string trimmed(Trim(read));
        if (trimmed.empty())
            return result;
        const std::string lowered = Lowered(trimmed);
        for (const char* element : {"::before", "::after", "::first-line", "::first-letter", "::marker"})
            if (lowered.find(element) != std::string::npos)
                Warn(std::string("'") + element + "' is not supported");
        if (trimmed.size() > kMaxSelectorBytes || Compounds(trimmed).size() > kMaxCompounds)
        {
            Warn("a selector is too long and is left out");
            return result;
        }

        // Every way :is() and :where() are written out weighs what the selector does.
        const long long browser = Weigh(trimmed, false);
        std::vector<Selector> pending = {{trimmed, 0, false}};
        size_t made = 0;
        while (!pending.empty())
        {
            const Selector next = std::move(pending.back());
            pending.pop_back();
            bool failed = false;
            std::vector<Selector> expanded;
            if (!Expand(next, expanded, failed))
            {
                result.push_back(Rooted(next, browser));
                continue;
            }

            made += expanded.size();
            if (failed || made > kMaxAlternatives)
            {
                Warn("':is()' and ':where()' take a few simple selectors only: '" + trimmed + "' is left out");
                return {};
            }

            pending.insert(pending.end(), expanded.rbegin(), expanded.rend());
        }

        return result;
    }

    bool WithinRuleLimit(size_t selectors, size_t declarations)
    {
        if (selectors == 0)
            g_declarations = 0;
        g_declarations += declarations;
        if (selectors < kMaxSelectors && g_declarations <= kMaxImportedDeclarations)
            return true;
        Warn(selectors < kMaxSelectors ? "the selectors of the style sheet take more than 262144 declarations: the rest is left out"
                                       : "the style sheet has more than 8192 selectors: the rest is left out");
        return false;
    }

    void AddRootFontSize(PropertyDictionary& properties)
    {
        if (const Property* size = properties.GetProperty(PropertyId::FontSize))
            properties.SetProperty(g_ids.rootFontSize, Property(*size));
    }

    // ---- Declarations and values ----

    void RegisterProperties()
    {
        g_warnings.clear();
        ResetBackgroundInstancer(); // its parsers belong to the specification that is new
        auto add = [](const std::string& name, const char* initial, const char* parser) {
            return Rml::StyleSheetSpecification::RegisterProperty(name, initial, false, false).AddParser(parser).GetId();
        };
        for (int side = 0; side < 4; side++)
        {
            g_ids.style[side] = Rml::StyleSheetSpecification::RegisterProperty(std::string("border-") + kSides[side] + "-style", "auto", false, true)
                                    .AddParser("keyword", "auto=0, none=1, hidden=1, solid=2, dashed=2, dotted=2, double=2, groove=2, ridge=2, inset=2, outset=2")
                                    .GetId();
        }

        Rml::StyleSheetSpecification::RegisterShorthand("border-style", "border-top-style, border-right-style, border-bottom-style, border-left-style",
            Rml::ShorthandType::Box);
        for (const LonghandSpec& spec : kLonghands)
            g_ids.*(spec.field) = add(spec.name, "", "string");
        g_ids.rootFontSize = add("-weft-root-font-size", "0px", "length_percent");
        weft::grid::RegisterProperties();
        Rml::StyleSheetSpecification::RegisterProperty("order", "0", false, true).AddParser("number");
    }

    bool Declare(const PropertySpecification& specification, PropertyDictionary& dictionary, const std::string& name, const std::string& value)
    {
        const std::string read = UnescapedNames(value);
        std::string_view trimmed = Trim(read);
        bool important = false;
        if (const size_t bang = trimmed.rfind('!'); bang != std::string_view::npos && Lowered(Trim(trimmed.substr(bang + 1))) == "important")
        {
            important = true;
            trimmed = Trim(trimmed.substr(0, bang));
        }

        const bool custom = StartsWith(name, "--");
        const std::string key = custom ? name : Lowered(name);
        Declaration declaration{specification, {}, {}};
        const std::string text(trimmed);
        if (text.empty())
        {
            // An ordinary property is left as it is, without a word: the engine's own written-out styles may say `background-image: `.
            if (!custom)
                return true;
            declaration.out.SetCustomProperty(key, Property(Rml::String(), Unit::VAR_EXPRESSION));
        }
        else if (custom ? !specification.ParsePropertyDeclaration(declaration.out, key, text) : !Declared(declaration, key, text))
            return false;

        const int flags = important ? kImportant : -1;
        // What is there and ranks higher stays: an important declaration before a plain one of the same block.
        auto stays = [&](const Property* existing) { return existing != nullptr && Rank(existing->specificity) > Rank(flags); };
        for (PropertyId id : declaration.resets)
            if (!stays(dictionary.GetProperty(id)))
                dictionary.RemoveProperty(id);
        for (const auto& [id, property] : declaration.out.GetProperties())
        {
            if (stays(dictionary.GetProperty(id)))
                continue;
            Property copy = property;
            copy.specificity = flags;
            dictionary.SetProperty(id, copy);
        }

        for (const auto& [customName, property] : declaration.out.GetCustomProperties())
        {
            if (stays(dictionary.GetCustomProperty(customName)))
                continue;
            Property copy = property;
            copy.specificity = flags;
            dictionary.SetCustomProperty(customName, copy);
        }

        for (const auto& [id, property] : declaration.out.GetVarShorthands())
        {
            if (stays(dictionary.GetVarShorthand(id)))
                continue;
            Property copy = property;
            copy.specificity = flags;
            dictionary.SetVarShorthand(id, copy);
        }

        return true;
    }

    std::vector<PropertyId> Resets(const std::string& name, const std::string& value) { return ResetsOf(Lowered(name), value); }

    bool NamesImages(const PropertyDictionary& properties) { return properties.GetProperty(g_ids.image) != nullptr; }

    Keyword ReadKeyword(PropertyId id, const std::string& value)
    {
        const std::string word = Lowered(Trim(value));
        const Rml::PropertyDefinition* definition = Rml::StyleSheetSpecification::GetProperty(id);
        const bool inherited = definition != nullptr && definition->IsInherited();
        if (word == "inherit" || (inherited && (word == "unset" || word == "revert")))
            return Keyword::Inherit;
        if (word == "initial" || word == "unset" || word == "revert")
            return Keyword::Initial;
        if (word == "currentcolor"
            && (IsBorderColour(id) || id == PropertyId::Color || id == PropertyId::BackgroundColor || id == PropertyId::ImageColor || id == PropertyId::CaretColor))
            return Keyword::CurrentColour;
        return Keyword::None;
    }

    Property Initial(PropertyId id)
    {
        if (IsBorderColour(id))
            return CurrentColourProperty();
        if (std::find(std::begin(g_ids.style), std::end(g_ids.style), id) != std::end(g_ids.style))
            return Property((int)kNone, Unit::KEYWORD);
        if (const char* text = InitialText(id))
            return Property(Rml::String(text), Unit::STRING);
        const Rml::PropertyDefinition* definition = Rml::StyleSheetSpecification::GetProperty(id);
        return definition != nullptr && definition->GetDefaultValue() != nullptr ? *definition->GetDefaultValue() : Property();
    }

    bool DeclareKeyword(PropertyDictionary& dictionary, ShorthandId id, const std::string& value)
    {
        const std::string word = Lowered(Trim(value));
        if (word != "inherit" && word != "initial" && word != "unset" && word != "revert")
            return false;
        for (PropertyId longhand : Rml::StyleSheetSpecification::GetShorthandUnderlyingProperties(id))
        {
            if (ReadKeyword(longhand, word) == Keyword::Inherit)
                SetMarker(dictionary, longhand, "inherit");
            else
                dictionary.SetProperty(longhand, Initial(longhand));
        }

        return true;
    }

    int DeclareShorthand(const PropertySpecification& specification, PropertyDictionary& dictionary, ShorthandId id, const std::string& value)
    {
        const std::string name = Rml::StyleSheetSpecification::GetShorthandName(id);
        if (name == "border")
        {
            Border border;
            if (!ReadBorder(specification, value, border))
                return 0;
            for (int side = 0; side < 4; side++)
                if (!SetBorder(specification, dictionary, side, border))
                    return 0;
            return 1;
        }
        for (int side = 0; side < 4; side++)
        {
            if (name == std::string("border-") + kSides[side])
            {
                Border border;
                return ReadBorder(specification, value, border) && SetBorder(specification, dictionary, side, border);
            }
        }
        if (name == "border-style")
        {
            return Box(Split(Lowered(value), ' '), [&](int side, const std::string& word) {
                BorderStyle style;
                if (!IsStyleWord(word, style))
                    return false;
                SetStyle(dictionary, side, style);
                return true;
            });
        }
        if (name == "border-width")
            return Box(Split(value, ' '), [&](int side, const std::string& width) { return Set(specification, dictionary, kBorderWidths[side], WidthWord(Lowered(width))); });
        if (name == "border-color")
            return Box(Split(value, ' '), [&](int side, const std::string& colour) { return SetColour(specification, dictionary, kBorderColours[side], colour); });
        if (name == "background")
            return Background(specification, dictionary, value);
        if (name == "font")
            return Font(specification, dictionary, value) ? 1 : -1;
        return weft::grid::DeclareShorthand(specification, dictionary, id, value);
    }

    SuppressMathWarnings::SuppressMathWarnings(bool active) : active(active), previous(g_suppress_math_warnings)
    {
        if (active)
            g_suppress_math_warnings = true;
    }

    SuppressMathWarnings::~SuppressMathWarnings()
    {
        if (active)
            g_suppress_math_warnings = previous;
    }

    bool Prepare(const std::string& value, std::string& prepared, weft::calc::ExprPtr* out_calc, bool* out_had_math)
    {
        if (out_calc)
            out_calc->reset();
        if (out_had_math)
            *out_had_math = false;
        prepared = value;
        // A quarter millimetre, which RmlUi does not count in.
        if (value.size() > 1 && Lower(value.back()) == 'q')
        {
            double number = 0;
            std::string unit;
            if (ParseNumber(value, number, unit) && unit == "q")
                prepared = Number(number / 4) + "mm";
        }

        std::string name, out;
        size_t inside = 0, from = 0;
        for (size_t at = FindMath(prepared, from, name, inside); at != std::string::npos; at = FindMath(prepared, from, name, inside))
        {
            if (out_had_math)
                *out_had_math = true;
            double folded_value = 0.0;
            std::string folded_unit;
            weft::calc::ExprPtr expr;
            size_t consumed = 0;
            const std::string_view rest = std::string_view(prepared).substr(inside);
            const weft::calc::Status status =
                weft::calc::ParseFunction(rest, name, consumed, folded_value, folded_unit, out_calc ? &expr : nullptr, prepared);
            if (status != weft::calc::Status::Ok)
            {
                WarnMath(status, value);
                return false;
            }

            if (expr)
            {
                const bool whole = Trim(std::string_view(prepared).substr(0, at)).empty() &&
                    Trim(std::string_view(prepared).substr(inside + consumed)).empty();
                if (!whole)
                {
                    WarnMath(weft::calc::Status::MixedUnits, value);
                    return false;
                }

                *out_calc = std::move(expr);
                return true;
            }

            out.append(prepared, from, at - from);
            out += Number(folded_value) + folded_unit;
            from = inside + consumed;
        }

        if (from > 0)
        {
            out.append(prepared, from, std::string::npos);
            prepared = std::move(out);
        }

        return true;
    }

    void Limit(Rml::Property& property)
    {
        if (!Rml::Any(property.unit & Rml::Unit::NUMERIC) || property.value.GetType() != Rml::Variant::FLOAT)
            return;
        // What a browser holds a length to. Layout and drawing count pixels in an int, which a number like 1e999 does not fit.
        constexpr float kLargest = 33554432;
        const float number = property.value.Get<float>();
        if (!(std::abs(number) <= kLargest))
            property.value = std::isnan(number) ? 0.0f : std::copysign(kLargest, number);
    }

    bool ParseColour(Rml::Colourb& colour, const std::string& value)
    {
        Rgba rgba;
        if (value.size() > 4096 || !Colour(value, rgba, 0))
            return false;
        auto byte = [](double channel) { return (Rml::byte)std::lround(std::clamp(std::isfinite(channel) ? channel : 0.0, 0.0, 1.0) * 255); };
        colour = Rml::Colourb(byte(rgba.r), byte(rgba.g), byte(rgba.b), byte(rgba.a));
        return true;
    }

    bool ParseTransitions(Property& property, const std::string& value)
    {
        const std::vector<std::string> items = Split(value, ',');
        if (items.empty() || items.size() > kMaxListItems)
            return false;
        std::vector<Rml::Transition> read;
        for (const std::string& item : items)
        {
            Rml::Transition transition;
            transition.tween = EaseTween();
            Rml::PropertyIdSet ids;
            bool all = false, named = false, none = false, factor = false;
            int times = 0;
            for (const std::string& word : Split(item, ' '))
            {
                float seconds = 0;
                double number = 0;
                std::string unit;
                Rml::Tween tween;
                if (Lowered(word) == "none")
                    none = true;
                else if (Lowered(word) == "all")
                    all = true;
                else if (Time(word, seconds) && times < 2)
                {
                    // A delay may be negative, a duration may not.
                    if (times == 0 && seconds < 0)
                        return false;
                    (times++ == 0 ? transition.duration : transition.delay) = seconds;
                }
                else if (ParseNumber(word, number, unit) && unit.empty() && !factor && number >= 0 && number <= 1)
                {
                    transition.reverse_adjustment_factor = (float)number;
                    factor = true;
                }
                else if (Easing(word, tween))
                    transition.tween = tween;
                else if (IsName(word[0]) && !IsDigit(word[0]) && word.find('(') == std::string::npos)
                {
                    named = true;
                    if (!PropertyIds(word, ids))
                        Warn("there is no transition of '" + word + "'");
                }
                else
                    return false;
            }

            if (none)
            {
                if (items.size() > 1 || named || all)
                    return false;
                property = Property(Rml::TransitionList{true, false, {}}, Unit::TRANSITION);
                return true;
            }

            CheckDelay(transition.delay);
            if (!named || all)
            {
                transition.id = PropertyId::Invalid;
                read.push_back(transition);
                continue;
            }

            for (PropertyId id : ids)
            {
                transition.id = id;
                read.push_back(transition);
            }
        }

        property = Property(Transitions(read), Unit::TRANSITION);
        return true;
    }

    bool ParseAnimations(Property& property, const std::string& value)
    {
        const std::vector<std::string> items = Split(value, ',');
        if (items.empty() || items.size() > kMaxListItems)
            return false;
        Rml::AnimationList list;
        for (const std::string& item : items)
        {
            Rml::Animation animation;
            animation.tween = EaseTween();
            int times = 0;
            bool counted = false;
            for (const std::string& word : Split(item, ' '))
            {
                const std::string lower = Lowered(word);
                float seconds = 0;
                double number = 0;
                std::string unit;
                Rml::Tween tween;
                if (lower == "none")
                {
                    if (items.size() > 1)
                        return false;
                    property = Property(Rml::AnimationList{}, Unit::ANIMATION);
                    return true;
                }
                if (lower == "infinite" && !counted)
                {
                    animation.num_iterations = -1;
                    counted = true;
                }
                else if (lower == "alternate")
                    animation.alternate = true;
                else if (lower == "paused")
                    animation.paused = true;
                else if (lower == "normal" || lower == "running" || lower == "backwards")
                    continue;
                else if (lower == "reverse" || lower == "alternate-reverse" || lower == "forwards" || lower == "both")
                    Warn("an animation cannot be '" + lower + "'");
                else if (Time(word, seconds) && times < 2)
                {
                    if (times == 0 && seconds < 0)
                        return false;
                    (times++ == 0 ? animation.duration : animation.delay) = seconds;
                }
                else if (ParseNumber(word, number, unit) && unit.empty() && !counted && number >= 0)
                {
                    animation.num_iterations = (int)std::lround(std::min(number, 1e9));
                    counted = true;
                }
                else if (Easing(word, tween))
                    animation.tween = tween;
                else if (animation.name.empty() && word.find('(') == std::string::npos && !IsDigit(word[0]))
                    animation.name = Unquoted(word);
                else
                    return false;
            }

            if (animation.name.empty())
                return false;
            CheckDelay(animation.delay);
            if (animation.duration > 0 && animation.num_iterations != 0)
                list.push_back(std::move(animation));
        }

        property = Property(std::move(list), Unit::ANIMATION);
        return true;
    }

    float Ease(bool steps, const float* curve, float t)
    {
        if (steps)
        {
            const float count = curve[0];
            const int kind = (int)curve[1];
            float step = std::floor(t * count);
            if (kind == 1 || kind == 3)
                step += 1;
            const float jumps = kind == 2 ? count - 1 : kind == 3 ? count + 1 : count;
            return std::clamp(step, 0.f, jumps) / jumps;
        }

        if (t <= 0 || t >= 1)
            return std::clamp(t, 0.f, 1.f);
        auto at = [](float a, float b, float s) { return 3 * (1 - s) * (1 - s) * s * a + 3 * (1 - s) * s * s * b + s * s * s; };
        // x goes up with s: halve until it is at t.
        float low = 0, high = 1, s = t;
        for (int i = 0; i < 40; i++)
        {
            s = (low + high) * 0.5f;
            (at(curve[0], curve[2], s) < t ? low : high) = s;
        }

        return at(curve[1], curve[3], s);
    }

    std::string EasingName(bool steps, const float* curve)
    {
        if (!steps)
            return "cubic-bezier(" + Number(curve[0]) + "," + Number(curve[1]) + "," + Number(curve[2]) + "," + Number(curve[3]) + ")";
        static const char* const kKinds[] = {"end", "start", "jump-none", "jump-both"};
        return "steps(" + Number(curve[0]) + "," + kKinds[std::clamp((int)curve[1], 0, 3)] + ")";
    }

    // ---- The cascade ----

    bool IsInherit(const Property& property)
    {
        return property.unit == Unit::UNKNOWN && property.value.GetType() == Rml::Variant::STRING && property.value.GetReference<Rml::String>() == "inherit";
    }

    bool IsCurrentColour(const Property& property)
    {
        return property.unit == Unit::UNKNOWN && property.value.GetType() == Rml::Variant::STRING && property.value.GetReference<Rml::String>() == "currentcolor";
    }

    bool IsBorderColour(PropertyId id)
    {
        return id == PropertyId::BorderTopColor || id == PropertyId::BorderRightColor || id == PropertyId::BorderBottomColor || id == PropertyId::BorderLeftColor;
    }

    const Property& CurrentColourProperty()
    {
        static const Property current(Rml::String("currentcolor"), Unit::UNKNOWN);
        return current;
    }

    bool Compose(PropertyId id, const Sources& sources, Property& result, std::string& key)
    {
        key.clear();
        const bool composed = id == PropertyId::Transition ? ComposeTransition(sources, result, key)
            : id == PropertyId::Animation                  ? ComposeAnimation(sources, result, key)
            : id == PropertyId::Decorator                  ? ComposeDecorator(sources, result, key)
                                                           : false;
        if (composed)
            result.definition = Rml::StyleSheetSpecification::GetProperty(id);
        return composed;
    }

    uint32_t WriterOf(const Property& property, const Rml::Element& element)
    {
        if (property.writer_is_final)
            return property.writer;
        const Rml::ElementDocument* document = element.GetOwnerDocument();
        if (property.source && document != nullptr)
            return BothWriters(document->writers.files, property.writer);
        return property.writer != 0 ? property.writer : element.writers.files;
    }

    void FinishValues(Rml::Element* element, Rml::Style::ComputedValues& values, Rml::PropertyIdSet& dirty, const Rml::PropertyIdSet& currentColours)
    {
        Rml::ElementStyle* style = element->GetStyle();
        using SetWidth = void (Rml::Style::ComputedValues::*)(int16_t);
        using SetColourValue = void (Rml::Style::ComputedValues::*)(Rml::Colourb);
        const SetWidth widths[4] = {&Rml::Style::ComputedValues::border_top_width, &Rml::Style::ComputedValues::border_right_width,
            &Rml::Style::ComputedValues::border_bottom_width, &Rml::Style::ComputedValues::border_left_width};
        const SetColourValue colours[4] = {&Rml::Style::ComputedValues::border_top_color, &Rml::Style::ComputedValues::border_right_color,
            &Rml::Style::ComputedValues::border_bottom_color, &Rml::Style::ComputedValues::border_left_color};
        const bool colourChanged = dirty.Contains(PropertyId::Color);

        for (int side = 0; side < 4; side++)
        {
            const Property* declared = style->GetLocalPropertyWithResolvedVariables(g_ids.style[side]);
            const int kind = declared != nullptr && declared->unit == Unit::KEYWORD ? declared->Get<int>() : kAuto;
            if (kind == kNone)
                (values.*widths[side])(0);
            else if (kind == kSolid && style->GetLocalProperty(kBorderWidths[side]) == nullptr)
                (values.*widths[side])(3);
            if (dirty.Contains(g_ids.style[side]))
                dirty.Insert(kBorderWidths[side]);

            // Without a colour of its own a border has that of the text.
            const Property* colour = style->GetLocalProperty(kBorderColours[side]);
            const Rml::Element* parent = element->GetParentNode();
            const bool current_colour = colour == nullptr || IsCurrentColour(*colour) || currentColours.Contains(kBorderColours[side])
                || (IsInherit(*colour) && (parent == nullptr || const_cast<Rml::Element*>(parent)->GetLocalProperty(kBorderColours[side]) == nullptr));
            if (current_colour)
            {
                (values.*colours[side])(values.color());
                if (colourChanged)
                    dirty.Insert(kBorderColours[side]);
            }
        }

        auto current = [&](PropertyId id, SetColourValue set) {
            const Property* property = style->GetLocalProperty(id);
            if (!currentColours.Contains(id) && (property == nullptr || !IsCurrentColour(*property)))
                return;
            if (set != nullptr)
                (values.*set)(values.color());
            if (colourChanged)
                dirty.Insert(id);
        };
        current(PropertyId::BackgroundColor, &Rml::Style::ComputedValues::background_color);
        current(PropertyId::ImageColor, &Rml::Style::ComputedValues::image_color);
        current(PropertyId::CaretColor, nullptr);
    }

    float RootFontSize(Rml::Element* element, float dpRatio, Rml::Vector2f viewport)
    {
        const Property* property = element->GetStyle()->GetLocalPropertyWithResolvedVariables(g_ids.rootFontSize);
        if (property == nullptr)
            return 0;
        // The root has nothing above it: relative sizes count from the 16px of CSS.
        constexpr float kInitial = 16;
        if (property->value.GetType() == Rml::Variant::CALCEXPR)
        {
            const Rml::CalcExprPtr& expr = property->value.GetReference<Rml::CalcExprPtr>();
            if (!expr)
                return 0;
            weft::calc::Context ctx;
            ctx.font_size = kInitial;
            ctx.document_font_size = kInitial;
            ctx.dp_ratio = dpRatio;
            ctx.viewport = viewport;
            ctx.percent_base = kInitial;
            ctx.em_uses_percent_base = true;
            return std::max(0.f, weft::calc::Evaluate(*expr, ctx));
        }
        if (!Rml::Any(property->unit & Unit::NUMERIC))
            return 0;
        const Rml::NumericValue value = property->GetNumericValue();
        switch (value.unit)
        {
        case Unit::PERCENT: return value.number * 0.01f * kInitial;
        case Unit::EM:
        case Unit::REM: return value.number * kInitial;
        case Unit::DP: return value.number * dpRatio;
        case Unit::VW: return value.number * viewport.x * 0.01f;
        case Unit::VH: return value.number * viewport.y * 0.01f;
        case Unit::VMIN: return value.number * std::min(viewport.x, viewport.y) * 0.01f;
        case Unit::VMAX: return value.number * std::max(viewport.x, viewport.y) * 0.01f;
        case Unit::PX: return value.number;
        default:
        {
            const double factor = weft::css_tokens::PhysicalFactorToPx(value.unit);
            return factor > 0.0 ? (float)(value.number * factor * dpRatio) : 0;
        }
        }
    }

    bool IsFontSizeOfRoot(Rml::Element* element)
    {
        const Property* size = element->GetStyle()->GetLocalProperty(PropertyId::FontSize);
        const Property* root = element->GetStyle()->GetLocalProperty(g_ids.rootFontSize);
        return size != nullptr && root != nullptr && size->specificity == root->specificity && *size == *root;
    }

    Rml::FontFaceHandle FontFace(const std::string& families, Rml::Style::FontStyle style, Rml::Style::FontWeight weight, int size)
    {
        Rml::FontEngineInterface* fonts = Rml::GetFontEngineInterface();
        static const std::unordered_set<std::string> kGeneric = {"serif", "sans-serif", "monospace", "cursive", "fantasy", "system-ui", "ui-serif", "ui-sans-serif",
            "ui-monospace", "ui-rounded", "math", "emoji"};
        for (const std::string& family : Split(families, ','))
        {
            std::string name = Unquoted(family);
            if (kGeneric.count(name) != 0)
                name = "inter";
            if (const Rml::FontFaceHandle handle = fonts->GetFontFaceHandle(name, style, weight, size))
                return handle;
        }

        if (families.empty())
            return 0;
        const Rml::FontFaceHandle handle = fonts->GetFontFaceHandle("inter", style, weight, size);
        if (handle != 0)
        {
            Place place("", 0);
            Warn("the font '" + families.substr(0, 200) + "' is not loaded");
        }

        return handle;
    }

    // ---- var() ----

    Substitution::Substitution()
    {
        if (g_substitutionDepth++ == 0)
            g_substitutions = 0;
        g_substitutions++;
    }

    Substitution::~Substitution() { g_substitutionDepth--; }

    bool Substitution::Allows(size_t length) const { return g_substitutions <= kMaxSubstitutions && g_substitutionDepth <= 64 && length <= kMaxSubstitutedBytes; }
}
