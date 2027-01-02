#include "weft_css_internal.h"

namespace weft::css::detail
{
        // ---- Composing ----

        std::string TextOf(const Source& source)
        {
            return source.property != nullptr && source.property->unit == Unit::STRING ? std::string(source.property->Get<Rml::String>()) : std::string();
        }

        template <typename T>
        const T& Cycled(const std::vector<T>& list, size_t i)
        {
            return list[i % list.size()];
        }

        // The longhands that have a say over the property of the same name, as lists.
        struct Lists
        {
            std::vector<std::vector<std::string>> values;
            bool any = false;
        };

        Lists ReadLists(const Source& base, const std::vector<PropertyId>& ids, const Sources& sources, std::string& key)
        {
            Lists lists;
            for (PropertyId id : ids)
            {
                const Source source = sources(id);
                lists.values.emplace_back();
                if (source.property == nullptr || source.property->unit != Unit::STRING || (base.property != nullptr && source.priority < base.priority))
                    continue;
                const std::string text = TextOf(source);
                key += std::to_string((int)id) + ':' + text + ';';
                lists.values.back() = Split(text, ',');
                if (lists.values.back().size() > kMaxListItems)
                    lists.values.back().resize(kMaxListItems);
                lists.any = true;
            }

            return lists;
        }

        float Seconds(const std::vector<std::string>& list, size_t i, float otherwise)
        {
            float seconds = otherwise;
            if (!list.empty())
                Time(Cycled(list, i), seconds);
            return seconds;
        }

        Rml::Tween Timing(const std::vector<std::string>& list, size_t i, Rml::Tween otherwise)
        {
            Rml::Tween tween = otherwise;
            if (!list.empty())
                Easing(Cycled(list, i), tween);
            return tween;
        }

        // The list RmlUi gets from the items of a transition, each of one property or, with PropertyId::Invalid, of all. "all" covers what came before
        // it, and a later item what came before for its property. With "all", the items after it stay, those without a duration too: they take their
        // property out of it (ElementStyle::TransitionPropertyChanges).
        Rml::TransitionList Transitions(const std::vector<Rml::Transition>& items)
        {
            std::vector<Rml::Transition> chosen;
            for (const Rml::Transition& item : items)
            {
                if (item.id == PropertyId::Invalid)
                    chosen.clear();
                else
                    chosen.erase(std::remove_if(chosen.begin(), chosen.end(), [&](const Rml::Transition& other) { return other.id == item.id; }), chosen.end());
                chosen.push_back(item);
            }

            Rml::TransitionList list{false, false, {}};
            list.all = !chosen.empty() && chosen[0].id == PropertyId::Invalid && chosen[0].duration > 0;
            for (const Rml::Transition& item : chosen)
                if (list.all || (item.id != PropertyId::Invalid && item.duration > 0))
                    list.transitions.push_back(item);
            if (list.transitions.empty())
                list = {true, false, {}};
            return list;
        }

        bool ComposeTransition(const Sources& sources, Property& result, std::string& key)
        {
            const Source base = sources(PropertyId::Transition);
            const Lists lists = ReadLists(base, TransitionLonghands(), sources, key);
            if (!lists.any)
                return false;
            const auto &names = lists.values[0], &durations = lists.values[1], &delays = lists.values[2], &timings = lists.values[3];

            Rml::TransitionList declared;
            if (base.property != nullptr && base.property->unit == Unit::TRANSITION)
            {
                declared = base.property->value.GetReference<Rml::TransitionList>();
                key += base.property->Get<Rml::String>() + (declared.all ? "all" : "");
            }

            std::vector<Rml::Transition> items;
            auto add = [&](PropertyId id, size_t i, const Rml::Transition& otherwise) {
                Rml::Transition transition = otherwise;
                transition.id = id;
                transition.duration = Seconds(durations, i, otherwise.duration);
                transition.delay = Seconds(delays, i, otherwise.delay);
                transition.tween = Timing(timings, i, otherwise.tween);
                items.push_back(transition);
            };
            Rml::Transition plain;
            plain.tween = EaseTween();

            if (!names.empty())
            {
                for (size_t i = 0; i < names.size(); i++)
                {
                    const Rml::Transition& otherwise = declared.transitions.empty() ? plain : Cycled(declared.transitions, i);
                    Rml::PropertyIdSet ids;
                    if (Lowered(names[i]) == "all")
                        add(PropertyId::Invalid, i, otherwise);
                    else if (Lowered(names[i]) != "none" && PropertyIds(names[i], ids))
                        for (PropertyId id : ids)
                            add(id, i, otherwise);
                }
            }
            else if (!declared.transitions.empty())
            {
                for (size_t i = 0; i < declared.transitions.size(); i++)
                    add(declared.transitions[i].id, i, declared.transitions[i]);
            }
            else if (base.property == nullptr)
                add(PropertyId::Invalid, 0, plain);

            result = Property(Transitions(items), Unit::TRANSITION);
            return true;
        }

        bool ComposeAnimation(const Sources& sources, Property& result, std::string& key)
        {
            const Source base = sources(PropertyId::Animation);
            const Lists lists = ReadLists(base, AnimationLonghands(), sources, key);
            if (!lists.any)
                return false;
            const auto &names = lists.values[0], &durations = lists.values[1], &delays = lists.values[2], &timings = lists.values[3], &counts = lists.values[4],
                       &directions = lists.values[5], &plays = lists.values[6];

            Rml::AnimationList declared;
            if (base.property != nullptr && base.property->unit == Unit::ANIMATION)
            {
                declared = base.property->value.GetReference<Rml::AnimationList>();
                key += base.property->Get<Rml::String>();
            }

            Rml::AnimationList list;
            const size_t count = !names.empty() ? names.size() : declared.size();
            for (size_t i = 0; i < count; i++)
            {
                Rml::Animation animation;
                if (declared.empty())
                    animation.tween = EaseTween();
                else
                    animation = Cycled(declared, i);
                if (!names.empty())
                    animation.name = Unquoted(names[i]);
                animation.duration = Seconds(durations, i, animation.duration);
                animation.delay = Seconds(delays, i, animation.delay);
                animation.tween = Timing(timings, i, animation.tween);
                if (!counts.empty())
                {
                    const std::string& text = Cycled(counts, i);
                    if (Lowered(text) == "infinite")
                        animation.num_iterations = -1;
                    else
                    {
                        double n = 0;
                        std::string unit;
                        if (ParseNumber(text, n, unit) && unit.empty() && std::isfinite(n))
                            animation.num_iterations = (int)std::lround(std::clamp(n, 0.0, 1e9));
                    }
                }
                if (!directions.empty())
                    animation.alternate = Lowered(Cycled(directions, i)) == "alternate";
                if (!plays.empty())
                    animation.paused = Lowered(Cycled(plays, i)) == "paused";
                if (Lowered(animation.name) != "none" && animation.duration > 0 && animation.num_iterations != 0)
                    list.push_back(std::move(animation));
            }

            result = Property(std::move(list), Unit::ANIMATION);
            return true;
        }

        bool ComposeDecorator(const Sources& sources, Property& result, std::string& key)
        {
            const Source image = sources(g_ids.image);
            if (image.property == nullptr || image.property->unit != Unit::STRING)
                return false;
            const Source decorator = sources(PropertyId::Decorator);
            const std::string text = TextOf(image);
            if (text.empty() || (decorator.property != nullptr && decorator.priority > image.priority))
                return false;

            const std::vector<std::string> images = Split(text, ',');
            auto list = [&](PropertyId id, const char* otherwise) {
                const Source source = sources(id);
                std::vector<std::string> items = source.property != nullptr && source.property->unit == Unit::STRING ? Split(TextOf(source), ',') : std::vector<std::string>();
                if (items.empty())
                    items.emplace_back(otherwise);
                return items;
            };
            const std::vector<std::string> positions = list(g_ids.position, "0% 0%"), sizes = list(g_ids.size, "auto"), repeats = list(g_ids.repeat, "repeat");

            Rml::DecoratorInstancer* background = GetBackgroundInstancer();
            if (Rml::Factory::GetDecoratorInstancer("weft-background") != background)
                Rml::Factory::RegisterDecoratorInstancer("weft-background", background);

            Rml::DecoratorDeclarationList declarations;
            std::string value;
            const PropertySpecification& specification = Rml::StyleSheetSpecification::GetPropertySpecification();
            for (size_t i = 0; i < images.size() && i < kMaxListItems; i++)
            {
                std::string address;
                if (Address(images[i], address))
                {
                    AddBackgroundLayer(declarations, address, Cycled(sizes, i), Cycled(positions, i), Cycled(repeats, i));
                    value += "weft-background(" + address + '|' + Cycled(sizes, i) + '|' + Cycled(positions, i) + '|' + Cycled(repeats, i) + "), ";
                }
                else if (IsGradient(images[i]))
                {
                    PropertyDictionary parsed;
                    if (!specification.ParsePropertyDeclaration(parsed, PropertyId::Decorator, images[i]))
                    {
                        Warn("'" + images[i].substr(0, 120) + "' is not understood");
                        continue;
                    }

                    const Property* property = parsed.GetProperty(PropertyId::Decorator);
                    if (property == nullptr || property->unit != Unit::DECORATOR)
                        continue;
                    const Rml::DecoratorsPtr gradients = property->Get<Rml::DecoratorsPtr>();
                    if (!gradients)
                        continue;
                    declarations.list.insert(declarations.list.end(), gradients->list.begin(), gradients->list.end());
                    value += images[i] + ", ";
                }
            }

            key += std::to_string(decorator.priority) + value + (image.property->source ? image.property->source->path : std::string());
            if (declarations.list.empty())
                result = Property(Rml::DecoratorsPtr(), Unit::DECORATOR);
            else
            {
                declarations.value = value;
                result = Property(Rml::DecoratorsPtr(Rml::MakeShared<Rml::DecoratorDeclarationList>(std::move(declarations))), Unit::DECORATOR);
            }

            result.source = image.property->source;
            result.writer = image.property->writer;
            result.writer_is_final = true;
            key += ';' + std::to_string(result.writer);
            return true;
        }

        // ---- Selectors ----

        std::vector<Compound> Compounds(const std::string& selector)
        {
            std::vector<Compound> compounds;
            int depth = 0;
            char quote = 0, combinator = 0;
            std::string text;
            auto submit = [&] {
                if (!text.empty())
                {
                    compounds.push_back({compounds.empty() ? (char)0 : combinator == 0 ? ' ' : combinator, text});
                    text.clear();
                    combinator = 0;
                }
            };
            for (size_t i = 0; i < selector.size(); i++)
            {
                const char c = selector[i];
                if (c == '\\' && i + 1 < selector.size())
                {
                    text += c;
                    text += selector[++i];
                    continue;
                }

                if (quote != 0)
                    quote = c == quote ? 0 : quote;
                else if (c == '"' || c == '\'')
                    quote = c;
                else if (c == '(' || c == '[')
                    depth++;
                else if (c == ')' || c == ']')
                    depth--;
                else if (depth <= 0 && (IsSpace(c) || c == '>' || c == '+' || c == '~'))
                {
                    submit();
                    if (!IsSpace(c))
                        combinator = c;
                    continue;
                }

                text += c;
            }

            submit();
            return compounds;
        }

        std::string Written(const std::vector<Compound>& compounds)
        {
            std::string result;
            for (const Compound& compound : compounds)
            {
                if (compound.combinator == ' ')
                    result += ' ';
                else if (compound.combinator != 0)
                    result += std::string(" ") + compound.combinator + " ";
                result += compound.text;
            }

            return result;
        }

        // A compound selector taken apart: its type, and the rest in the pieces that begin with '.', '#', ':' and '['.
        void Pieces(const std::string& compound, std::string& type, std::vector<std::string>& pieces)
        {
            // Where the piece that goes on at `from` ends.
            auto end = [&](size_t from) {
                int depth = 0;
                char quote = 0;
                size_t j = from;
                for (; j < compound.size(); j++)
                {
                    const char c = compound[j];
                    if (c == '\\')
                    {
                        j++;
                        continue;
                    }

                    if (quote != 0)
                        quote = c == quote ? 0 : quote;
                    else if (c == '"' || c == '\'')
                        quote = c;
                    else if (depth == 0 && (c == '.' || c == '#' || c == ':' || c == '['))
                        break;
                    else if (c == '(' || c == '[')
                        depth++;
                    else if (c == ')' || c == ']')
                        depth--;
                }

                return std::min(j, compound.size());
            };

            size_t i = 0;
            if (!compound.empty() && compound[0] != '.' && compound[0] != '#' && compound[0] != ':' && compound[0] != '[')
            {
                i = end(0);
                type = compound.substr(0, i);
            }

            while (i < compound.size())
            {
                size_t stop;
                if (compound[i] == '[')
                {
                    char quote = 0;
                    for (stop = i + 1; stop < compound.size(); stop++)
                    {
                        const char c = compound[stop];
                        if (c == '\\')
                            stop++;
                        else if (quote != 0)
                            quote = c == quote ? 0 : quote;
                        else if (c == '"' || c == '\'')
                            quote = c;
                        else if (c == ']')
                            break;
                    }

                    stop = std::min(stop + 1, compound.size());
                }
                else
                    stop = end(i + (compound.compare(i, 2, "::") == 0 ? 2 : 1));
                pieces.push_back(compound.substr(i, stop - i));
                i = stop;
            }
        }

        // The specificity of one selector in RmlUi's units. As a browser counts it, or (`written`) as RmlUi counts what it reads: it keeps one id of
        // a compound selector, and takes "::a" for a pseudo-class. :not() is the same in both, since RmlUi asks here (StyleSheetFactory).
        long long Weigh(const std::string& selector, bool written, int depth)
        {
            if (depth > kMaxParentheses)
                return 0;
            long long weight = 0;
            for (const Compound& compound : Compounds(selector))
            {
                std::string type;
                std::vector<std::string> pieces;
                Pieces(compound.text, type, pieces);
                weight += type.empty() || type == "*" ? 0 : 10'000;
                bool id = false;
                for (const std::string& piece : pieces)
                {
                    if (piece[0] == '#')
                    {
                        weight += written && id ? 0 : 1'000'000;
                        id = true;
                        continue;
                    }

                    const std::string lower = Lowered(piece);
                    if (StartsWith(lower, ":where("))
                        continue;
                    if ((StartsWith(lower, ":not(") || StartsWith(lower, ":is(")) && EndsWith(lower, ")"))
                    {
                        const size_t open = piece.find('(');
                        long long most = 0;
                        for (const std::string& argument : Split(piece.substr(open + 1, piece.size() - open - 2), ','))
                            most = std::max(most, Weigh(argument, false, depth + 1));
                        weight += most;
                        continue;
                    }

                    weight += !written && StartsWith(lower, "::") ? 10'000 : 100'000;
                }
            }

            return std::min<long long>(weight, kMaxSelectorSpecificity);
        }

        std::string Written(const std::string& type, const std::vector<std::string>& pieces)
        {
            std::string result = type;
            for (const std::string& piece : pieces)
                result += piece;
            return result.empty() ? "*" : result;
        }

        // Writes out one :is() or :where(). False when there is none; `failed` when it cannot be done.
        bool Expand(const Selector& selector, std::vector<Selector>& into, bool& failed)
        {
            const std::vector<Compound> compounds = Compounds(selector.text);
            for (size_t c = 0; c < compounds.size(); c++)
            {
                std::string type;
                std::vector<std::string> pieces;
                Pieces(compounds[c].text, type, pieces);
                for (size_t p = 0; p < pieces.size(); p++)
                {
                    const std::string lower = Lowered(pieces[p]);
                    if ((!StartsWith(lower, ":where(") && !StartsWith(lower, ":is(")) || !EndsWith(lower, ")"))
                        continue;
                    const size_t open = pieces[p].find('(');
                    for (const std::string& argument : Split(pieces[p].substr(open + 1, pieces[p].size() - open - 2), ','))
                    {
                        if (Compounds(argument).size() != 1 || into.size() > kMaxAlternatives)
                        {
                            failed = true;
                            return true;
                        }

                        std::string otherType;
                        std::vector<std::string> otherPieces;
                        Pieces(argument, otherType, otherPieces);
                        if (!type.empty() && type != "*" && !otherType.empty() && otherType != "*" && type != otherType)
                            continue; // never matches
                        std::vector<std::string> merged = pieces;
                        merged.erase(merged.begin() + (std::ptrdiff_t)p);
                        merged.insert(merged.end(), otherPieces.begin(), otherPieces.end());
                        // RmlUi keeps one id of a compound selector: two different ones match nothing.
                        std::string first;
                        const bool twoIds = std::any_of(merged.begin(), merged.end(), [&](const std::string& piece) {
                            if (piece[0] != '#')
                                return false;
                            if (first.empty())
                                first = piece;
                            return piece != first;
                        });
                        if (twoIds)
                            continue;
                        std::vector<Compound> copy = compounds;
                        copy[c].text = Written(type.empty() || type == "*" ? otherType : type, merged);
                        into.push_back({Written(copy), 0, false});
                    }

                    return true;
                }
            }

            return false;
        }

        // html and :root are the body. `specificity` of the result is what is to be added to RmlUi's own, so that it is `browser`, that of the selector
        // as written in the sheet.
        Selector Rooted(const Selector& selector, long long browser)
        {
            std::vector<Compound> compounds = Compounds(selector.text);
            Selector result{"", 0, false};
            bool previousRoot = false;
            std::vector<Compound> kept;
            for (Compound& compound : compounds)
            {
                std::string type;
                std::vector<std::string> pieces;
                Pieces(compound.text, type, pieces);
                const bool html = Lowered(type) == "html";
                bool root = false;
                for (size_t p = pieces.size(); p-- > 0;)
                    if (Lowered(pieces[p]) == ":root")
                    {
                        root = true;
                        pieces.erase(pieces.begin() + (std::ptrdiff_t)p);
                    }

                // "html body" is one element here.
                if (previousRoot && Lowered(type) == "body" && (compound.combinator == ' ' || compound.combinator == '>'))
                {
                    std::string rootType;
                    std::vector<std::string> rootPieces;
                    Pieces(kept.back().text, rootType, rootPieces);
                    pieces.insert(pieces.end(), rootPieces.begin(), rootPieces.end());
                    compound.combinator = kept.back().combinator;
                    compound.text = Written("body", pieces);
                    kept.back() = compound;
                    previousRoot = false;
                    continue;
                }

                previousRoot = html || root;
                if (html || root)
                {
                    if (compounds.size() == 1)
                    {
                        // What the root declares is what the page inherits: below every rule that names the body.
                        result.root = true;
                        browser = std::max<long long>(0, browser - (html ? 10'000 : 0) - (root ? 95'000 : 0));
                    }

                    compound.text = Written("body", pieces);
                }

                kept.push_back(compound);
            }

            result.text = Written(kept);
            result.specificity = (int)(browser - Weigh(result.text, true));
            return result;
        }

} // namespace weft::css::detail
