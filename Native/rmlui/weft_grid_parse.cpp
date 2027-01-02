#include "weft_grid_internal.h"

namespace weft::grid::detail
{
        // ---- Small text helpers ----

        bool IsSpace(char c) { return c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f'; }
        bool IsDigit(char c) { return c >= '0' && c <= '9'; }
        bool IsAlpha(char c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'); }
        bool IsIdentChar(char c) { return IsAlpha(c) || IsDigit(c) || c == '-' || c == '_' || static_cast<unsigned char>(c) >= 0x80; }
        char Lower(char c) { return (c >= 'A' && c <= 'Z') ? static_cast<char>(c - 'A' + 'a') : c; }

        std::string Lowered(std::string_view text)
        {
            std::string out(text);
            for (char& c : out)
                c = Lower(c);
            return out;
        }

        std::string_view Trim(std::string_view text)
        {
            while (!text.empty() && IsSpace(text.front()))
                text.remove_prefix(1);
            while (!text.empty() && IsSpace(text.back()))
                text.remove_suffix(1);
            return text;
        }

        bool StartsWith(std::string_view text, std::string_view prefix)
        {
            return text.size() >= prefix.size() && text.substr(0, prefix.size()) == prefix;
        }

        bool EndsWith(std::string_view text, std::string_view suffix)
        {
            return text.size() >= suffix.size() && text.substr(text.size() - suffix.size()) == suffix;
        }

        std::vector<std::string_view> SplitTopLevel(std::string_view text, char sep)
        {
            std::vector<std::string_view> out;
            int depth = 0;
            size_t start = 0;
            bool in_token = false;
            for (size_t i = 0; i < text.size(); ++i)
            {
                const char c = text[i];
                if (c == '(' || c == '[')
                {
                    if (sep == ' ' && !in_token)
                    {
                        start = i;
                        in_token = true;
                    }
                    ++depth;
                }
                else if (c == ')' || c == ']')
                {
                    if (depth > 0)
                        --depth;
                }
                else if (depth == 0 && ((sep == ' ' && IsSpace(c)) || (sep != ' ' && c == sep)))
                {
                    if (sep == ' ')
                    {
                        if (in_token)
                        {
                            out.push_back(text.substr(start, i - start));
                            in_token = false;
                        }
                    }
                    else
                    {
                        out.push_back(Trim(text.substr(start, i - start)));
                        start = i + 1;
                    }
                }
                else if (!in_token && sep == ' ')
                {
                    start = i;
                    in_token = true;
                }
            }

            if (sep == ' ')
            {
                if (in_token)
                    out.push_back(text.substr(start));
            }
            else
            {
                out.push_back(Trim(text.substr(start)));
            }
            return out;
        }

        bool HasBalancedParens(std::string_view text)
        {
            int depth = 0;
            for (char c : text)
            {
                if (c == '(')
                {
                    if (++depth > 8)
                        return false;
                }
                else if (c == ')')
                {
                    if (--depth < 0)
                        return false;
                }
            }
            return depth == 0;
        }

        bool ParseNumber(std::string_view text, double& out_number, std::string& out_unit)
        {
            text = Trim(text);
            size_t i = 0;
            if (i < text.size() && (text[i] == '+' || text[i] == '-'))
                ++i;
            size_t digits = 0;
            while (i < text.size() && IsDigit(text[i]))
            {
                ++i;
                ++digits;
            }
            if (i < text.size() && text[i] == '.')
            {
                ++i;
                while (i < text.size() && IsDigit(text[i]))
                {
                    ++i;
                    ++digits;
                }
            }
            if (digits == 0)
                return false;
            if (i + 1 < text.size() && (text[i] == 'e' || text[i] == 'E') &&
                (IsDigit(text[i + 1]) || ((text[i + 1] == '+' || text[i + 1] == '-') && i + 2 < text.size() && IsDigit(text[i + 2]))))
            {
                i += 2;
                while (i < text.size() && IsDigit(text[i]))
                    ++i;
            }
            const std::string num_str(text.substr(0, i));
            char* end_ptr = nullptr;
            out_number = std::strtod(num_str.c_str(), &end_ptr);
            if (!end_ptr || static_cast<size_t>(end_ptr - num_str.c_str()) != num_str.size() || !std::isfinite(out_number))
                return false;
            out_unit = Lowered(text.substr(i));
            return true;
        }

        bool ParseStrictInt(std::string_view text, int& out_value)
        {
            text = Trim(text);
            if (text.empty())
                return false;
            size_t i = 0;
            bool negative = false;
            if (text[i] == '+' || text[i] == '-')
            {
                negative = (text[i] == '-');
                ++i;
            }
            if (i >= text.size())
                return false;
            int64_t val = 0;
            for (; i < text.size(); ++i)
            {
                if (!IsDigit(text[i]))
                    return false;
                val = val * 10 + (text[i] - '0');
                if (val > 1000000000LL)
                    val = 1000000000LL;
            }
            out_value = static_cast<int>(negative ? -val : val);
            return true;
        }

        bool IsValidCustomIdent(std::string_view text)
        {
            if (text.empty() || text.size() > 256)
                return false;
            const char first = text[0];
            if (IsDigit(first))
                return false;
            if (text == "-" || text == "--")
                return false;
            if (text.size() >= 2 && text[0] == '-' && IsDigit(text[1]))
                return false;
            for (char c : text)
                if (!IsIdentChar(c))
                    return false;
            const std::string lower = Lowered(text);
            if (lower == "auto" || lower == "span" || lower == "initial" || lower == "inherit" || lower == "unset" || lower == "revert" || lower == "default")
                return false;
            return true;
        }

        int CountTrailingZeros64(uint64_t x)
        {
#if defined(__GNUC__) || defined(__clang__)
            return __builtin_ctzll(x);
#elif defined(_MSC_VER) && defined(_M_X64)
            unsigned long index = 0;
            _BitScanForward64(&index, x);
            return static_cast<int>(index);
#else
            int count = 0;
            while ((x & 1ULL) == 0ULL)
            {
                x >>= 1;
                ++count;
            }
            return count;
#endif
        }

        int CountBits64(uint64_t x)
        {
#if defined(__GNUC__) || defined(__clang__)
            return __builtin_popcountll(x);
#else
            int count = 0;
            while (x != 0ULL)
            {
                x &= (x - 1ULL);
                ++count;
            }
            return count;
#endif
        }

        // ---- Track definitions & parsing ----

        bool ParseLengthUnit(std::string_view unit, double& number, Unit& out_unit)
        {
            if (unit == "px" || (unit.empty() && number == 0.0))
            {
                out_unit = Unit::PX;
                return true;
            }
            if (unit == "%")
            {
                out_unit = Unit::PERCENT;
                return true;
            }
            if (unit == "dp")
            {
                out_unit = Unit::DP;
                return true;
            }
            if (unit == "em")
            {
                out_unit = Unit::EM;
                return true;
            }
            if (unit == "rem")
            {
                out_unit = Unit::REM;
                return true;
            }
            if (unit == "vw")
            {
                out_unit = Unit::VW;
                return true;
            }
            if (unit == "vh")
            {
                out_unit = Unit::VH;
                return true;
            }
            if (unit == "vmin")
            {
                out_unit = Unit::VMIN;
                return true;
            }
            if (unit == "vmax")
            {
                out_unit = Unit::VMAX;
                return true;
            }
            if (unit == "in")
            {
                out_unit = Unit::INCH;
                return true;
            }
            if (unit == "cm")
            {
                out_unit = Unit::CM;
                return true;
            }
            if (unit == "mm")
            {
                out_unit = Unit::MM;
                return true;
            }
            if (unit == "q")
            {
                number *= 0.25;
                out_unit = Unit::MM;
                return true;
            }
            if (unit == "pt")
            {
                out_unit = Unit::PT;
                return true;
            }
            if (unit == "pc")
            {
                out_unit = Unit::PC;
                return true;
            }
            return false;
        }

        bool ParseTrackBreadth(std::string_view token, bool allow_flex, TrackBreadth& out)
        {
            token = Trim(token);
            if (token.empty())
                return false;
            const std::string lower = Lowered(token);
            if (lower == "auto")
            {
                out = {TrackBreadth::Kind::Auto, {}, 0.f};
                return true;
            }
            if (lower == "min-content")
            {
                out = {TrackBreadth::Kind::MinContent, {}, 0.f};
                return true;
            }
            if (lower == "max-content")
            {
                out = {TrackBreadth::Kind::MaxContent, {}, 0.f};
                return true;
            }
            double number = 0.0;
            std::string unit;
            if (!ParseNumber(lower, number, unit))
                return false;
            if (number < 0.0)
                return false;
            if (unit == "fr")
            {
                if (!allow_flex)
                    return false;
                out = {TrackBreadth::Kind::Flex, {}, static_cast<float>(std::min(number, 1e6))};
                return true;
            }
            Unit length_unit = Unit::PX;
            if (!ParseLengthUnit(unit, number, length_unit))
                return false;
            const float clamped = static_cast<float>(std::clamp(number, 0.0, static_cast<double>(kMaxTrackSizePx)));
            out = {length_unit == Unit::PERCENT ? TrackBreadth::Kind::Percent : TrackBreadth::Kind::Length, NumericValue{clamped, length_unit}, 0.f};
            return true;
        }

        bool ParseTrackSize(std::string_view token, TrackSize& out)
        {
            token = Trim(token);
            if (token.empty())
                return false;
            const std::string lower = Lowered(token);
            if (StartsWith(lower, "minmax(") && EndsWith(lower, ")"))
            {
                const std::string_view inside = token.substr(7, token.size() - 8);
                const std::vector<std::string_view> args = SplitTopLevel(inside, ',');
                if (args.size() != 2)
                    return false;
                if (!ParseTrackBreadth(args[0], false, out.min_b))
                    return false;
                if (!ParseTrackBreadth(args[1], true, out.max_b))
                    return false;
                return true;
            }
            TrackBreadth breadth;
            if (!ParseTrackBreadth(token, true, breadth))
                return false;
            if (breadth.IsFlex())
            {
                // Per CSS Grid §7.2.3, `<flex>` alone is equivalent to `minmax(auto, <flex>)`.
                out.min_b = {TrackBreadth::Kind::Auto, {}, 0.f};
                out.max_b = breadth;
            }
            else
            {
                out.min_b = breadth;
                out.max_b = breadth;
            }
            return true;
        }

        bool ParseAutoTrackList(std::string_view text, std::vector<TrackSize>& out)
        {
            out.clear();
            if (text.size() > kMaxTrackDefBytes)
                return false;
            text = Trim(text);
            if (text.empty())
                return false;
            if (text.find('[') != std::string_view::npos || text.find(']') != std::string_view::npos)
            {
                weft::css::Warn("named grid lines are not supported (use grid-template-areas)");
                return false;
            }
            if (!HasBalancedParens(text))
                return false;
            const std::vector<std::string_view> tokens = SplitTopLevel(text, ' ');
            if (tokens.empty() || static_cast<int>(tokens.size()) > kMaxTracks)
                return false;
            out.reserve(tokens.size());
            for (std::string_view tok : tokens)
            {
                TrackSize size;
                if (!ParseTrackSize(tok, size))
                    return false;
                out.push_back(size);
            }
            return true;
        }

        bool ParseTrackList(std::string_view text, TrackList& out, bool emit_warnings)
        {
            out = {};
            if (text.size() > kMaxTrackDefBytes)
            {
                if (emit_warnings)
                    weft::css::Warn("grid track list is too large");
                return false;
            }
            text = Trim(text);
            if (text.empty())
                return false;
            if (Lowered(text) == "none")
                return true;
            if (text.find('[') != std::string_view::npos || text.find(']') != std::string_view::npos)
            {
                if (emit_warnings)
                    weft::css::Warn("named grid lines are not supported (use grid-template-areas)");
                return false;
            }
            if (!HasBalancedParens(text))
                return false;

            const std::vector<std::string_view> tokens = SplitTopLevel(text, ' ');
            if (tokens.empty())
                return false;

            int total_fixed_tracks = 0;
            bool seen_auto_repeat = false;

            for (std::string_view tok : tokens)
            {
                const std::string lower = Lowered(tok);
                if (StartsWith(lower, "repeat(") && EndsWith(lower, ")"))
                {
                    const std::string_view inside = tok.substr(7, tok.size() - 8);
                    const std::vector<std::string_view> args = SplitTopLevel(inside, ',');
                    if (args.size() != 2 || args[0].empty() || args[1].empty())
                        return false;
                    const std::string count_lower = Lowered(args[0]);
                    const std::vector<std::string_view> inner_tokens = SplitTopLevel(args[1], ' ');
                    if (inner_tokens.empty())
                        return false;

                    std::vector<TrackSize> repeated;
                    repeated.reserve(std::min<size_t>(inner_tokens.size(), static_cast<size_t>(kMaxTracks)));
                    for (std::string_view inner_tok : inner_tokens)
                    {
                        const std::string inner_lower = Lowered(inner_tok);
                        if (StartsWith(inner_lower, "repeat("))
                            return false; // nested repeat() is invalid
                        TrackSize ts;
                        if (!ParseTrackSize(inner_tok, ts))
                            return false;
                        repeated.push_back(ts);
                    }

                    if (count_lower == "auto-fill" || count_lower == "auto-fit")
                    {
                        if (seen_auto_repeat)
                            return false; // at most one auto-repeat per track list
                        for (const TrackSize& ts : repeated)
                        {
                            if (!ts.IsFixedSize())
                                return false; // auto-repeat requires fixed-size track definitions
                        }
                        seen_auto_repeat = true;
                        out.repeat_mode = (count_lower == "auto-fill") ? TrackList::RepeatMode::AutoFill : TrackList::RepeatMode::AutoFit;
                        out.repeat_tracks = std::move(repeated);
                    }
                    else
                    {
                        int repeat_count = 0;
                        if (!ParseStrictInt(args[0], repeat_count) || repeat_count < 1)
                            return false;
                        if (repeat_count > kMaxTracks ||
                            static_cast<int64_t>(total_fixed_tracks) + static_cast<int64_t>(repeat_count) * static_cast<int64_t>(repeated.size()) > kMaxTracks)
                        {
                            if (emit_warnings)
                                weft::css::Warn("grid supports at most 1000 tracks per axis");
                            return false;
                        }
                        std::vector<TrackSize>& dest = seen_auto_repeat ? out.after : out.before;
                        for (int r = 0; r < repeat_count; ++r)
                            dest.insert(dest.end(), repeated.begin(), repeated.end());
                        total_fixed_tracks += repeat_count * static_cast<int>(repeated.size());
                    }
                }
                else
                {
                    TrackSize ts;
                    if (!ParseTrackSize(tok, ts))
                        return false;
                    if (total_fixed_tracks + 1 > kMaxTracks)
                    {
                        if (emit_warnings)
                            weft::css::Warn("grid supports at most 1000 tracks per axis");
                        return false;
                    }
                    std::vector<TrackSize>& dest = seen_auto_repeat ? out.after : out.before;
                    dest.push_back(ts);
                    ++total_fixed_tracks;
                }
            }

            if (seen_auto_repeat)
            {
                if (total_fixed_tracks >= kMaxTracks)
                {
                    if (emit_warnings)
                        weft::css::Warn("grid supports at most 1000 tracks per axis");
                    return false;
                }
                for (const TrackSize& ts : out.before)
                    if (!ts.IsFixedSize())
                        return false;
                for (const TrackSize& ts : out.after)
                    if (!ts.IsFixedSize())
                        return false;
            }
            return true;
        }

        // ---- grid-template-areas parsing ----

        bool IsNullAreaToken(std::string_view token)
        {
            if (token.empty())
                return false;
            for (char c : token)
                if (c != '.')
                    return false;
            return true;
        }

        bool ParseTemplateAreas(std::string_view text, TemplateAreas& out, bool emit_warnings)
        {
            out = {};
            if (text.size() > kMaxAreaStringBytes)
            {
                if (emit_warnings)
                    weft::css::Warn("grid-template-areas is too large");
                return false;
            }
            text = Trim(text);
            if (text.empty())
                return false;
            if (Lowered(text) == "none")
                return true;

            std::vector<std::string> row_strings;
            size_t i = 0;
            while (i < text.size())
            {
                while (i < text.size() && IsSpace(text[i]))
                    ++i;
                if (i >= text.size())
                    break;
                const char quote = text[i];
                if (quote != '"' && quote != '\'')
                    return false;
                ++i;
                std::string row;
                bool closed = false;
                while (i < text.size())
                {
                    const char c = text[i++];
                    if (c == '\\' && i < text.size())
                    {
                        row += text[i++];
                        continue;
                    }
                    if (c == quote)
                    {
                        closed = true;
                        break;
                    }
                    row += c;
                }
                if (!closed)
                    return false;
                row_strings.push_back(std::move(row));
                if (static_cast<int>(row_strings.size()) > kMaxTracks)
                {
                    if (emit_warnings)
                        weft::css::Warn("grid supports at most 1000 tracks per axis");
                    return false;
                }
            }

            if (row_strings.empty())
                return false;

            struct AreaAccum
            {
                int r_min = kMaxTracks;
                int r_max = -1;
                int c_min = kMaxTracks;
                int c_max = -1;
                int count = 0;
            };

            std::unordered_map<std::string, AreaAccum> accum;
            int expected_cols = -1;

            for (int r = 0; r < static_cast<int>(row_strings.size()); ++r)
            {
                const std::vector<std::string_view> tokens = SplitTopLevel(row_strings[static_cast<size_t>(r)], ' ');
                if (tokens.empty())
                    return false;
                if (static_cast<int>(tokens.size()) > kMaxTracks)
                {
                    if (emit_warnings)
                        weft::css::Warn("grid supports at most 1000 tracks per axis");
                    return false;
                }
                if (expected_cols < 0)
                {
                    expected_cols = static_cast<int>(tokens.size());
                    if (static_cast<int64_t>(row_strings.size()) * static_cast<int64_t>(expected_cols) > kMaxAreaCells)
                    {
                        if (emit_warnings)
                            weft::css::Warn("grid-template-areas exceeds the maximum cell limit");
                        return false;
                    }
                }
                else if (static_cast<int>(tokens.size()) != expected_cols)
                {
                    return false; // ragged rows are invalid
                }

                for (int c = 0; c < expected_cols; ++c)
                {
                    const std::string_view tok = tokens[static_cast<size_t>(c)];
                    if (IsNullAreaToken(tok))
                        continue;
                    if (!IsValidCustomIdent(tok))
                        return false;
                    AreaAccum& a = accum[std::string(tok)];
                    a.r_min = std::min(a.r_min, r);
                    a.r_max = std::max(a.r_max, r);
                    a.c_min = std::min(a.c_min, c);
                    a.c_max = std::max(a.c_max, c);
                    ++a.count;
                }
            }

            // Every named area must form a single solid rectangle.
            for (const auto& [name, a] : accum)
            {
                const int rect_cells = (a.r_max - a.r_min + 1) * (a.c_max - a.c_min + 1);
                if (a.count != rect_cells)
                    return false;
                out.areas[name] = {a.r_min, a.r_max + 1, a.c_min, a.c_max + 1};
            }

            out.rows = static_cast<int>(row_strings.size());
            out.cols = expected_cols;
            return true;
        }

        // ---- Grid line placement parsing ----

        bool ParseGridLine(std::string_view text, GridLineSpec& out)
        {
            out = {};
            text = Trim(text);
            if (text.empty())
                return false;
            const std::vector<std::string_view> tokens = SplitTopLevel(text, ' ');
            if (tokens.size() == 1)
            {
                const std::string lower = Lowered(tokens[0]);
                if (lower == "auto")
                {
                    out.kind = GridLineSpec::Kind::Auto;
                    return true;
                }
                int line_num = 0;
                if (ParseStrictInt(tokens[0], line_num))
                {
                    if (line_num == 0)
                        return false; // grid line 0 is invalid
                    out.kind = GridLineSpec::Kind::Line;
                    out.number = std::clamp(line_num, -(kMaxTracks + 1), kMaxTracks + 1);
                    return true;
                }
                if (IsValidCustomIdent(tokens[0]))
                {
                    out.kind = GridLineSpec::Kind::Named;
                    out.name = std::string(tokens[0]);
                    return true;
                }
                return false;
            }
            if (tokens.size() == 2)
            {
                const std::string t0 = Lowered(tokens[0]);
                const std::string t1 = Lowered(tokens[1]);
                int span = 0;
                if (t0 == "span" && ParseStrictInt(tokens[1], span) && span >= 1)
                {
                    out.kind = GridLineSpec::Kind::Span;
                    out.number = std::min(span, kMaxTracks);
                    return true;
                }
                if (t1 == "span" && ParseStrictInt(tokens[0], span) && span >= 1)
                {
                    out.kind = GridLineSpec::Kind::Span;
                    out.number = std::min(span, kMaxTracks);
                    return true;
                }
                return false;
            }
            return false;
        }

        // ---- grid-auto-flow parsing ----

        bool ParseAutoFlow(std::string_view text, AutoFlow& out)
        {
            out = {};
            const std::vector<std::string_view> tokens = SplitTopLevel(Trim(text), ' ');
            if (tokens.empty() || tokens.size() > 2)
                return false;
            bool has_dir = false;
            bool has_dense = false;
            for (std::string_view tok : tokens)
            {
                const std::string lower = Lowered(tok);
                if (lower == "row" && !has_dir)
                {
                    out.column = false;
                    has_dir = true;
                }
                else if (lower == "column" && !has_dir)
                {
                    out.column = true;
                    has_dir = true;
                }
                else if (lower == "dense" && !has_dense)
                {
                    out.dense = true;
                    has_dense = true;
                }
                else
                {
                    return false;
                }
            }
            return true;
        }

        // ---- Property parsers (used for both direct declarations and var() substitutions) ----

        class GridParser final : public PropertyParser
        {
        public:
            enum class Kind { Tracks, AutoTracks, Areas, Line, AutoFlow };
            explicit GridParser(Kind kind) : kind(kind) {}

            bool ParseValue(Property& property, const String& value, const Rml::ParameterMap& /*parameters*/) const override
            {
                bool ok = false;
                switch (kind)
                {
                case Kind::Tracks:
                {
                    TrackList list;
                    ok = ParseTrackList(value, list, false);
                    break;
                }
                case Kind::AutoTracks:
                {
                    std::vector<TrackSize> list;
                    ok = ParseAutoTrackList(value, list);
                    break;
                }
                case Kind::Areas:
                {
                    TemplateAreas areas;
                    ok = ParseTemplateAreas(value, areas, false);
                    break;
                }
                case Kind::Line:
                {
                    GridLineSpec line;
                    ok = ParseGridLine(value, line);
                    break;
                }
                case Kind::AutoFlow:
                {
                    AutoFlow flow;
                    ok = ParseAutoFlow(value, flow);
                    break;
                }
                }
                if (!ok)
                    return false;
                property.value = Variant(value);
                property.unit = Unit::STRING;
                return true;
            }

        private:
            Kind kind;
        };

        void EnsureParser(const char* name, PropertyParser* parser)
        {
            if (StyleSheetSpecification::GetParser(name) == nullptr)
                StyleSheetSpecification::RegisterParser(name, parser);
        }

        std::string GetStringProp(Element* element, PropertyId id)
        {
            const Property* p = element->GetStyle()->GetLocalPropertyWithResolvedVariables(id);
            if (!p || p->unit != Unit::STRING)
                return std::string();
            return std::string(p->Get<String>());
        }

        void RegisterGridParsers()
        {
            static GridParser p_tracks(GridParser::Kind::Tracks);
            static GridParser p_auto_tracks(GridParser::Kind::AutoTracks);
            static GridParser p_areas(GridParser::Kind::Areas);
            static GridParser p_line(GridParser::Kind::Line);
            static GridParser p_auto_flow(GridParser::Kind::AutoFlow);

            EnsureParser("weft_grid_tracks", &p_tracks);
            EnsureParser("weft_grid_auto_tracks", &p_auto_tracks);
            EnsureParser("weft_grid_areas", &p_areas);
            EnsureParser("weft_grid_line", &p_line);
            EnsureParser("weft_grid_auto_flow", &p_auto_flow);
        }
} // namespace weft::grid::detail
