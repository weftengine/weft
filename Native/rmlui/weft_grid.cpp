#include "weft_grid.h"

#include <algorithm>
#include <cfloat>
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <string>
#include <string_view>
#include <unordered_map>
#include <utility>
#include <vector>

#if defined(_MSC_VER) && defined(_M_X64)
#include <intrin.h>
#endif

#include <RmlUi/Core/ElementText.h>
#include <RmlUi/Core/Box.h>
#include <RmlUi/Core/ComputedValues.h>
#include <RmlUi/Core/Element.h>
#include <RmlUi/Core/ElementScroll.h>
#include <RmlUi/Core/Log.h>
#include <RmlUi/Core/NumericValue.h>
#include <RmlUi/Core/Property.h>
#include <RmlUi/Core/PropertyDefinition.h>
#include <RmlUi/Core/PropertyParser.h>
#include <RmlUi/Core/PropertySpecification.h>
#include <RmlUi/Core/StyleSheetSpecification.h>
#include <RmlUi/Core/StyleTypes.h>
#include <RmlUi/Core/Unit.h>

#include "Core/ElementStyle.h"
#include "Core/Layout/ContainerBox.h"
#include "Core/Layout/FlexFormattingContext.h"
#include "Core/Layout/FormattingContext.h"
#include "Core/Layout/LayoutDetails.h"
#include "weft_css.h"

namespace weft::grid
{
    namespace
    {
        using Rml::Box;
        using Rml::BoxArea;
        using Rml::BoxDirection;
        using Rml::BoxEdge;
        using Rml::ComputedAxisSize;
        using Rml::ComputedValues;
        using Rml::ContainerBox;
        using Rml::Element;
        using Rml::ElementScroll;
        using Rml::FormattingContext;
        using Rml::FormattingContextType;
        using Rml::GridContainer;
        using Rml::LayoutBox;
        using Rml::LayoutDetails;
        using Rml::NumericValue;
        using Rml::Property;
        using Rml::PropertyDictionary;
        using Rml::PropertyId;
        using Rml::PropertyParser;
        using Rml::PropertySpecification;
        using Rml::RootBox;
        using Rml::ShorthandId;
        using Rml::ShorthandType;
        using Rml::String;
        using Rml::StyleSheetSpecification;
        using Rml::UniquePtr;
        using Rml::Unit;
        using Rml::Variant;
        using Rml::Vector2f;

        namespace Style = Rml::Style;

        // Strict bounds so untrusted pages cannot hang layout or allocate unbounded memory.
        constexpr int kMaxTracks = 1000;
        constexpr size_t kMaxTrackDefBytes = 16 * 1024;
        constexpr size_t kMaxAreaStringBytes = 16 * 1024;
        constexpr int kMaxAreaCells = 10000;
        // Grids inside grids. A level takes several KB of stack, and a Windows thread may have only 1 MB.
        constexpr int kMaxFormatDepth = 64;
        constexpr int kMaxMeasureDepth = 64;
        constexpr int kMaxItemsPerGrid = 100000;
        constexpr int kMaxPlacementWork = 400000;
        constexpr int kMaxSpanUpdates = 500000;
        constexpr size_t kMaxDenseHints = 512;
        constexpr float kMaxTrackSizePx = 33554432.f;
        constexpr float kInfinity = 1e30f;

        struct MeasureCache
        {
            std::unordered_map<Element*, float> min_content_w;
            std::unordered_map<Element*, float> max_content_w;
        };

        thread_local int g_format_depth = 0;
        thread_local int g_measure_depth = 0;
        thread_local MeasureCache* g_measure_cache = nullptr;

        struct ScopedFormatDepth
        {
            bool allowed = false;
            ScopedFormatDepth()
            {
                if (g_format_depth < kMaxFormatDepth)
                {
                    ++g_format_depth;
                    allowed = true;
                }
                else
                {
                    static bool warned = false;
                    if (!warned)
                    {
                        warned = true;
                        Rml::Log::Message(Rml::Log::LT_WARNING, "More than %d grids are nested in one another: what is inside the deepest is not laid out.", kMaxFormatDepth);
                    }
                }
            }
            ~ScopedFormatDepth()
            {
                if (allowed)
                    --g_format_depth;
            }
            ScopedFormatDepth(const ScopedFormatDepth&) = delete;
            ScopedFormatDepth& operator=(const ScopedFormatDepth&) = delete;
        };

        struct ScopedMeasureCache
        {
            UniquePtr<MeasureCache> owned;
            ScopedMeasureCache()
            {
                if (!g_measure_cache)
                {
                    owned = Rml::MakeUnique<MeasureCache>();
                    g_measure_cache = owned.get();
                }
            }
            ~ScopedMeasureCache()
            {
                if (owned)
                    g_measure_cache = nullptr;
            }
            ScopedMeasureCache(const ScopedMeasureCache&) = delete;
            ScopedMeasureCache& operator=(const ScopedMeasureCache&) = delete;
        };

        struct ScopedMeasureDepth
        {
            bool allowed = false;
            ScopedMeasureDepth()
            {
                if (g_measure_depth < kMaxMeasureDepth)
                {
                    ++g_measure_depth;
                    allowed = true;
                }
            }
            ~ScopedMeasureDepth()
            {
                if (allowed)
                    --g_measure_depth;
            }
            ScopedMeasureDepth(const ScopedMeasureDepth&) = delete;
            ScopedMeasureDepth& operator=(const ScopedMeasureDepth&) = delete;
        };

        struct GridIds
        {
            PropertyId template_columns = PropertyId::Invalid;
            PropertyId template_rows = PropertyId::Invalid;
            PropertyId template_areas = PropertyId::Invalid;
            PropertyId auto_columns = PropertyId::Invalid;
            PropertyId auto_rows = PropertyId::Invalid;
            PropertyId auto_flow = PropertyId::Invalid;
            PropertyId column_start = PropertyId::Invalid;
            PropertyId column_end = PropertyId::Invalid;
            PropertyId row_start = PropertyId::Invalid;
            PropertyId row_end = PropertyId::Invalid;
            PropertyId justify_items = PropertyId::Invalid;
            PropertyId justify_self = PropertyId::Invalid;

            ShorthandId sh_grid_column = ShorthandId::Invalid;
            ShorthandId sh_grid_row = ShorthandId::Invalid;
            ShorthandId sh_grid_area = ShorthandId::Invalid;
            ShorthandId sh_place_content = ShorthandId::Invalid;
            ShorthandId sh_place_items = ShorthandId::Invalid;
            ShorthandId sh_place_self = ShorthandId::Invalid;
        };

        GridIds g_ids;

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

        struct TrackBreadth
        {
            enum class Kind : uint8_t { Length, Percent, Flex, MinContent, MaxContent, Auto };

            Kind kind = Kind::Auto;
            NumericValue length{0.f, Unit::PX};
            float flex = 0.f;

            bool IsFixed() const { return kind == Kind::Length || kind == Kind::Percent; }
            bool IsIntrinsic() const { return kind == Kind::MinContent || kind == Kind::MaxContent || kind == Kind::Auto; }
            bool IsFlex() const { return kind == Kind::Flex; }
        };

        struct TrackSize
        {
            TrackBreadth min_b;
            TrackBreadth max_b;
            bool is_auto_repeat_member = false;

            bool IsFixedMin() const { return min_b.IsFixed(); }
            bool IsFixedMax() const { return max_b.IsFixed(); }
            bool IsFixedSize() const { return min_b.IsFixed() || max_b.IsFixed(); }
            bool IsFlex() const { return max_b.IsFlex(); }
            bool IsAutoMax() const { return max_b.kind == TrackBreadth::Kind::Auto; }
            bool HasIntrinsicMin() const { return min_b.IsIntrinsic(); }
            bool HasIntrinsicMax() const { return max_b.IsIntrinsic(); }
        };

        struct TrackList
        {
            enum class RepeatMode : uint8_t { None, AutoFill, AutoFit };

            std::vector<TrackSize> before;
            std::vector<TrackSize> repeat_tracks;
            RepeatMode repeat_mode = RepeatMode::None;
            std::vector<TrackSize> after;
        };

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

        struct NamedArea
        {
            int row_start = 0;
            int row_end = 0;
            int col_start = 0;
            int col_end = 0;
        };

        struct TemplateAreas
        {
            int rows = 0;
            int cols = 0;
            std::unordered_map<std::string, NamedArea> areas;
        };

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

        struct GridLineSpec
        {
            enum class Kind : uint8_t { Auto, Line, Span, Named };

            Kind kind = Kind::Auto;
            int number = 0;
            std::string name;
        };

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

        struct AutoFlow
        {
            bool column = false;
            bool dense = false;
        };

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

        // ---- Alignment helpers ----

        enum class SelfAlign : uint8_t { Start = 0, End = 1, Center = 2, Baseline = 3, Stretch = 4, Normal = 5 };
        enum class ContentAlign : uint8_t { Start = 0, End = 1, Center = 2, SpaceBetween = 3, SpaceAround = 4, SpaceEvenly = 5, Stretch = 6, Normal = 7 };

        SelfAlign ReadSelfAlignFromInt(int keyword, bool is_self_enum)
        {
            const int v = is_self_enum ? (keyword - 1) : keyword;
            switch (v)
            {
            case 0: return SelfAlign::Start;
            case 1: return SelfAlign::End;
            case 2: return SelfAlign::Center;
            case 3: return SelfAlign::Baseline;
            case 4: return SelfAlign::Stretch;
            default: return SelfAlign::Normal;
            }
        }

        SelfAlign GetAlignSelf(Element* item, Element* container)
        {
            const Property* self_p = item->GetStyle()->GetLocalPropertyWithResolvedVariables(PropertyId::AlignSelf);
            if (self_p && self_p->unit == Unit::KEYWORD && self_p->Get<int>() != 0)
                return ReadSelfAlignFromInt(self_p->Get<int>(), true);
            const Property* items_p = container->GetStyle()->GetLocalPropertyWithResolvedVariables(PropertyId::AlignItems);
            if (items_p && items_p->unit == Unit::KEYWORD)
                return ReadSelfAlignFromInt(items_p->Get<int>(), false);
            return SelfAlign::Normal;
        }

        SelfAlign GetJustifySelf(Element* item, Element* container)
        {
            const Property* self_p = item->GetStyle()->GetLocalPropertyWithResolvedVariables(g_ids.justify_self);
            if (self_p && self_p->unit == Unit::KEYWORD && self_p->Get<int>() != 0)
                return ReadSelfAlignFromInt(self_p->Get<int>(), true);
            const Property* items_p = container->GetStyle()->GetLocalPropertyWithResolvedVariables(g_ids.justify_items);
            if (items_p && items_p->unit == Unit::KEYWORD)
                return ReadSelfAlignFromInt(items_p->Get<int>(), false);
            return SelfAlign::Normal;
        }

        ContentAlign ReadContentAlign(Element* container, PropertyId id)
        {
            const Property* p = container->GetStyle()->GetLocalPropertyWithResolvedVariables(id);
            if (!p || p->unit != Unit::KEYWORD)
                return ContentAlign::Normal;
            switch (p->Get<int>())
            {
            case 0: return ContentAlign::Start;
            case 1: return ContentAlign::End;
            case 2: return ContentAlign::Center;
            case 3: return ContentAlign::SpaceBetween;
            case 4: return ContentAlign::SpaceAround;
            case 5: return ContentAlign::SpaceEvenly;
            case 6: return ContentAlign::Stretch;
            default: return ContentAlign::Normal;
            }
        }

        bool ShouldStretch(SelfAlign align, Element* item)
        {
            if (align == SelfAlign::Stretch)
                return true;
            if (align == SelfAlign::Normal)
                return !item->IsReplaced();
            return false;
        }

        // ---- Track resolving & sizing structures ----

        struct Track
        {
            TrackSize spec;
            float base_size = 0.f;
            float growth_limit = kInfinity;
            float planned_increase = 0.f;
            float item_incurred_increase = 0.f;
            float final_size = 0.f;
            float offset = 0.f;
            bool infinitely_growable = false;
            bool collapsed = false;
        };

        float ResolveBreadth(Element* container, const TrackBreadth& b, float available_size)
        {
            switch (b.kind)
            {
            case TrackBreadth::Kind::Length: return std::clamp(container->ResolveLength(b.length), 0.f, kMaxTrackSizePx);
            case TrackBreadth::Kind::Percent:
                return available_size >= 0.f ? std::clamp(b.length.number * 0.01f * available_size, 0.f, kMaxTrackSizePx) : 0.f;
            default: return 0.f;
            }
        }

        float FixedSizeForAutoRepeat(Element* container, const TrackSize& ts, float available_size)
        {
            if (ts.min_b.IsFixed())
                return ResolveBreadth(container, ts.min_b, available_size);
            if (ts.max_b.IsFixed())
                return ResolveBreadth(container, ts.max_b, available_size);
            return 0.f;
        }

        std::vector<TrackSize> ExpandTrackList(Element* container, const TrackList& list, float available_size, float gap)
        {
            std::vector<TrackSize> result;
            result.reserve(list.before.size() + list.after.size() + list.repeat_tracks.size());
            result.insert(result.end(), list.before.begin(), list.before.end());

            if (list.repeat_mode != TrackList::RepeatMode::None && !list.repeat_tracks.empty())
            {
                const int fixed_other = static_cast<int>(list.before.size() + list.after.size());
                const int max_reps = std::max(1, (kMaxTracks - fixed_other) / static_cast<int>(list.repeat_tracks.size()));
                int reps = 1;
                if (available_size >= 0.f)
                {
                    float repeat_sum = 0.f;
                    for (const TrackSize& ts : list.repeat_tracks)
                        repeat_sum += FixedSizeForAutoRepeat(container, ts, available_size);
                    repeat_sum += gap * static_cast<float>(list.repeat_tracks.size() - 1);

                    float outer_sum = 0.f;
                    for (const TrackSize& ts : list.before)
                        outer_sum += FixedSizeForAutoRepeat(container, ts, available_size);
                    for (const TrackSize& ts : list.after)
                        outer_sum += FixedSizeForAutoRepeat(container, ts, available_size);
                    outer_sum += gap * static_cast<float>(fixed_other);

                    const float denom = repeat_sum + gap;
                    if (denom > 0.f)
                    {
                        const float remaining = available_size - outer_sum;
                        const double raw = std::floor(static_cast<double>(remaining + gap) / static_cast<double>(denom));
                        if (std::isfinite(raw) && raw > 1.0)
                            reps = static_cast<int>(std::min<double>(raw, static_cast<double>(max_reps)));
                    }
                }
                reps = std::clamp(reps, 1, max_reps);
                for (int r = 0; r < reps; ++r)
                {
                    for (TrackSize ts : list.repeat_tracks)
                    {
                        ts.is_auto_repeat_member = true;
                        result.push_back(ts);
                    }
                }
            }

            result.insert(result.end(), list.after.begin(), list.after.end());
            if (static_cast<int>(result.size()) > kMaxTracks)
                result.resize(static_cast<size_t>(kMaxTracks));
            return result;
        }

        TrackSize GetImplicitTrackSpec(const std::vector<TrackSize>& auto_specs, int track_index, int explicit_start, int explicit_count)
        {
            if (auto_specs.empty())
            {
                TrackSize ts;
                ts.min_b.kind = TrackBreadth::Kind::Auto;
                ts.max_b.kind = TrackBreadth::Kind::Auto;
                return ts;
            }
            const int count = static_cast<int>(auto_specs.size());
            const int rel = track_index - explicit_start;
            int pick = 0;
            if (rel >= explicit_count)
                pick = (rel - explicit_count) % count;
            else if (rel < 0)
                pick = ((rel % count) + count) % count;
            return auto_specs[static_cast<size_t>(pick)];
        }

        // ---- Area & line resolution ----

        bool ResolveNamedAreaLine(const TemplateAreas& areas, const std::string& name, bool is_row, bool is_end, int& out_line)
        {
            if (auto it = areas.areas.find(name); it != areas.areas.end())
            {
                const NamedArea& a = it->second;
                out_line = is_row ? (is_end ? a.row_end : a.row_start) : (is_end ? a.col_end : a.col_start);
                return true;
            }
            if (EndsWith(name, "-start"))
            {
                const std::string base = name.substr(0, name.size() - 6);
                if (auto it = areas.areas.find(base); it != areas.areas.end())
                {
                    out_line = is_row ? it->second.row_start : it->second.col_start;
                    return true;
                }
            }
            if (EndsWith(name, "-end"))
            {
                const std::string base = name.substr(0, name.size() - 4);
                if (auto it = areas.areas.find(base); it != areas.areas.end())
                {
                    out_line = is_row ? it->second.row_end : it->second.col_end;
                    return true;
                }
            }
            return false;
        }

        struct AxisPlacement
        {
            bool definite = false;
            int start = 0; // 0-based track index (before origin shift, may be negative)
            int end = 0;   // exclusive track index
            int span = 1;  // used when !definite
        };

        AxisPlacement ResolveAxisPlacement(const GridLineSpec& raw_start, const GridLineSpec& raw_end, int explicit_count, const TemplateAreas& areas,
            bool is_row)
        {
            bool has_start = false;
            bool has_end = false;
            int start_line = 0;
            int end_line = 0;
            int start_span = 0;
            int end_span = 0;

            auto resolve_side = [&](const GridLineSpec& spec, bool is_end, bool& has_line, int& line_out, int& span_out) {
                switch (spec.kind)
                {
                case GridLineSpec::Kind::Auto: break;
                case GridLineSpec::Kind::Line:
                    has_line = true;
                    line_out = (spec.number > 0) ? (spec.number - 1) : (explicit_count + 1 + spec.number);
                    break;
                case GridLineSpec::Kind::Span: span_out = std::clamp(spec.number, 1, kMaxTracks); break;
                case GridLineSpec::Kind::Named:
                    if (ResolveNamedAreaLine(areas, spec.name, is_row, is_end, line_out))
                        has_line = true;
                    break;
                }
            };

            resolve_side(raw_start, false, has_start, start_line, start_span);
            resolve_side(raw_end, true, has_end, end_line, end_span);

            AxisPlacement p;
            if (has_start && has_end)
            {
                if (end_line < start_line)
                    std::swap(start_line, end_line);
                if (end_line == start_line)
                    end_line = start_line + 1;
                p.definite = true;
                p.start = start_line;
                p.end = end_line;
                p.span = std::clamp(end_line - start_line, 1, kMaxTracks);
            }
            else if (has_start)
            {
                p.definite = true;
                p.start = start_line;
                p.span = (end_span > 0) ? end_span : 1;
                p.end = p.start + p.span;
            }
            else if (has_end)
            {
                p.definite = true;
                p.end = end_line;
                p.span = (start_span > 0) ? start_span : 1;
                p.start = p.end - p.span;
            }
            else
            {
                p.definite = false;
                p.span = (start_span > 0) ? start_span : (end_span > 0 ? end_span : 1);
            }
            return p;
        }

        // ---- Fast bitset occupancy tracker for auto-placement ----

        struct OccupancyGrid
        {
            int minor_count = 1;
            int words_per_row = 1;
            int major_count = 0;
            int first_open_row = 0;
            int work = 0;
            int mark_work = 0;
            bool any_row_full = false;

            std::vector<uint64_t> bits;
            std::vector<int> row_free_count;
            std::vector<int> row_first_free;
            std::vector<int> row_max_run;
            std::vector<uint8_t> row_run_dirty;
            std::vector<int> next_open_row;
            std::vector<int> col_first_free;
            std::unordered_map<uint32_t, int> dense_row_hint;

            void Init(int in_minor_count)
            {
                minor_count = std::clamp(in_minor_count, 1, kMaxTracks);
                words_per_row = (minor_count + 63) / 64;
                major_count = 0;
                first_open_row = 0;
                work = 0;
                mark_work = 0;
                any_row_full = false;
                bits.clear();
                row_free_count.clear();
                row_first_free.clear();
                row_max_run.clear();
                row_run_dirty.clear();
                next_open_row.assign(1, 0);
                col_first_free.assign(static_cast<size_t>(minor_count), 0);
                dense_row_hint.clear();
            }

            void EnsureRows(int needed)
            {
                if (needed <= major_count)
                    return;
                needed = std::min(needed, kMaxTracks);
                if (needed <= major_count)
                    return;
                const int old_rows = major_count;
                bits.resize(static_cast<size_t>(needed) * static_cast<size_t>(words_per_row), 0ULL);
                row_free_count.resize(static_cast<size_t>(needed), minor_count);
                row_first_free.resize(static_cast<size_t>(needed), 0);
                row_max_run.resize(static_cast<size_t>(needed), minor_count);
                row_run_dirty.resize(static_cast<size_t>(needed), 0);
                next_open_row.resize(static_cast<size_t>(needed) + 1);
                for (int r = old_rows; r <= needed; ++r)
                    next_open_row[static_cast<size_t>(r)] = r;
                major_count = needed;
            }

            int FindNextOpenRow(int r)
            {
                if (r >= major_count)
                    return r;
                int root = r;
                while (root < major_count && next_open_row[static_cast<size_t>(root)] != root)
                    root = next_open_row[static_cast<size_t>(root)];
                while (r != root)
                {
                    const int nxt = next_open_row[static_cast<size_t>(r)];
                    next_open_row[static_cast<size_t>(r)] = root;
                    r = nxt;
                }
                return root;
            }

            void GrowMinor(int new_minor)
            {
                new_minor = std::clamp(new_minor, 1, kMaxTracks);
                if (new_minor <= minor_count)
                    return;
                const int old_minor = minor_count;
                const int old_words = words_per_row;
                const int new_words = (new_minor + 63) / 64;
                const int delta = new_minor - old_minor;

                if (new_words != old_words && major_count > 0)
                {
                    std::vector<uint64_t> new_bits(static_cast<size_t>(major_count) * static_cast<size_t>(new_words), 0ULL);
                    for (int r = 0; r < major_count; ++r)
                    {
                        const size_t src = static_cast<size_t>(r) * static_cast<size_t>(old_words);
                        const size_t dst = static_cast<size_t>(r) * static_cast<size_t>(new_words);
                        for (int w = 0; w < old_words; ++w)
                            new_bits[dst + static_cast<size_t>(w)] = bits[src + static_cast<size_t>(w)];
                    }
                    bits = std::move(new_bits);
                }

                minor_count = new_minor;
                words_per_row = new_words;
                for (int r = 0; r < major_count; ++r)
                {
                    row_free_count[static_cast<size_t>(r)] += delta;
                    row_run_dirty[static_cast<size_t>(r)] = 1;
                }
                col_first_free.resize(static_cast<size_t>(new_minor), 0);
                if (any_row_full)
                {
                    for (int r = 0; r <= major_count; ++r)
                        next_open_row[static_cast<size_t>(r)] = r;
                    any_row_full = false;
                    first_open_row = 0;
                }
            }

            bool IsCellOccupied(int mj, int mn) const
            {
                if (mj < 0 || mj >= major_count || mn < 0 || mn >= minor_count)
                    return false;
                const uint64_t word = bits[static_cast<size_t>(mj) * static_cast<size_t>(words_per_row) + static_cast<size_t>(mn >> 6)];
                return (word & (1ULL << (mn & 63))) != 0ULL;
            }

            bool IsRowRangeFree(int mj, int mn, int mn_span) const
            {
                if (mj < 0 || mj >= major_count)
                    return true;
                const size_t base = static_cast<size_t>(mj) * static_cast<size_t>(words_per_row);
                int c = mn;
                const int end = std::min(mn + mn_span, minor_count);
                while (c < end)
                {
                    const int wi = c >> 6;
                    const int bit = c & 63;
                    const int take = std::min(64 - bit, end - c);
                    const uint64_t mask = (take == 64) ? ~0ULL : (((1ULL << take) - 1ULL) << bit);
                    if ((bits[base + static_cast<size_t>(wi)] & mask) != 0ULL)
                        return false;
                    c += take;
                }
                return true;
            }

            bool IsRectFree(int mj, int mn, int mj_span, int mn_span)
            {
                ++work;
                if (mn < 0 || mn + mn_span > minor_count || mj < 0)
                    return false;
                const int r_end = std::min(mj + mj_span, major_count);
                for (int r = mj; r < r_end; ++r)
                {
                    if (!IsRowRangeFree(r, mn, mn_span))
                        return false;
                }
                return true;
            }

            void MarkOccupied(int mj, int mn, int mj_span, int mn_span)
            {
                if (mj < 0 || mn < 0 || mj >= kMaxTracks || mn >= minor_count || mark_work >= kMaxPlacementWork)
                    return;
                const int r_end = std::min(mj + mj_span, kMaxTracks);
                const int c_end = std::min(mn + mn_span, minor_count);
                EnsureRows(r_end);

                int first_dirty_row = -1;
                int last_dirty_row = -1;
                for (int r = FindNextOpenRow(mj); r < r_end; r = FindNextOpenRow(r + 1))
                {
                    const size_t base = static_cast<size_t>(r) * static_cast<size_t>(words_per_row);
                    int added = 0;
                    int c = mn;
                    while (c < c_end)
                    {
                        ++mark_work;
                        const int wi = c >> 6;
                        const int bit = c & 63;
                        const int take = std::min(64 - bit, c_end - c);
                        const uint64_t mask = (take == 64) ? ~0ULL : (((1ULL << take) - 1ULL) << bit);
                        uint64_t& word = bits[base + static_cast<size_t>(wi)];
                        const uint64_t newly_set = mask & ~word;
                        if (newly_set != 0ULL)
                        {
                            added += CountBits64(newly_set);
                            word |= mask;
                        }
                        c += take;
                    }
                    if (added > 0)
                    {
                        if (first_dirty_row < 0)
                            first_dirty_row = r;
                        last_dirty_row = r;
                        row_free_count[static_cast<size_t>(r)] -= added;
                        row_run_dirty[static_cast<size_t>(r)] = 1;
                        if (row_free_count[static_cast<size_t>(r)] <= 0)
                        {
                            row_free_count[static_cast<size_t>(r)] = 0;
                            next_open_row[static_cast<size_t>(r)] = FindNextOpenRow(r + 1);
                            any_row_full = true;
                        }
                        int& ff = row_first_free[static_cast<size_t>(r)];
                        while (ff < minor_count && IsCellOccupied(r, ff))
                            ++ff;
                    }
                    if (mark_work >= kMaxPlacementWork)
                        break;
                }

                if (first_dirty_row >= 0)
                {
                    for (int c = mn; c < c_end; ++c)
                    {
                        int& cf = col_first_free[static_cast<size_t>(c)];
                        if (first_dirty_row <= cf && cf <= last_dirty_row)
                        {
                            while (cf < major_count && IsCellOccupied(cf, c))
                                ++cf;
                        }
                    }
                }

                while (first_open_row < major_count && row_free_count[static_cast<size_t>(first_open_row)] == 0)
                    ++first_open_row;
            }

            int GetRowMaxRun(int r)
            {
                if (r >= major_count)
                    return minor_count;
                if (!row_run_dirty[static_cast<size_t>(r)])
                    return row_max_run[static_cast<size_t>(r)];

                const size_t base = static_cast<size_t>(r) * static_cast<size_t>(words_per_row);
                int best = 0;
                int run = 0;
                for (int wi = 0; wi < words_per_row; ++wi)
                {
                    const uint64_t word = bits[base + static_cast<size_t>(wi)];
                    const int col_start = wi << 6;
                    const int col_end = std::min(col_start + 64, minor_count);
                    const int width = col_end - col_start;
                    if (word == 0ULL)
                    {
                        run += width;
                        best = std::max(best, run);
                    }
                    else if (word == ~0ULL)
                    {
                        run = 0;
                    }
                    else
                    {
                        int bit = 0;
                        while (bit < width)
                        {
                            const uint64_t rem = (~word) >> bit;
                            const uint64_t valid_mask = (width - bit == 64) ? ~0ULL : ((1ULL << (width - bit)) - 1ULL);
                            const uint64_t free_bits = rem & valid_mask;
                            if (free_bits == 0ULL)
                            {
                                run = 0;
                                break;
                            }
                            const int skip = CountTrailingZeros64(free_bits);
                            if (skip > 0)
                            {
                                run = 0;
                                bit += skip;
                                continue;
                            }
                            const uint64_t occ_bits = (word >> bit);
                            const int free_len = (occ_bits == 0ULL) ? (width - bit) : std::min(CountTrailingZeros64(occ_bits), width - bit);
                            run += free_len;
                            best = std::max(best, run);
                            bit += free_len;
                        }
                    }
                }
                row_max_run[static_cast<size_t>(r)] = best;
                row_run_dirty[static_cast<size_t>(r)] = 0;
                return best;
            }

            // Finds the first free column >= `start_mn` in row `r` where `mn_span` fits (single row check).
            int FindFirstFreeCol(int r, int start_mn, int mn_span)
            {
                const int limit = minor_count - mn_span;
                if (start_mn > limit)
                    return -1;
                if (r >= major_count)
                    return start_mn;
                if (row_free_count[static_cast<size_t>(r)] < mn_span)
                    return -1;
                start_mn = std::max(start_mn, row_first_free[static_cast<size_t>(r)]);
                if (start_mn > limit)
                    return -1;
                if (mn_span > 1 && GetRowMaxRun(r) < mn_span)
                    return -1;

                const size_t base = static_cast<size_t>(r) * static_cast<size_t>(words_per_row);
                int c = start_mn;
                while (c <= limit)
                {
                    ++work;
                    if (work > kMaxPlacementWork)
                        return -1;
                    const int wi = c >> 6;
                    const int bit = c & 63;
                    const uint64_t free_word = (~bits[base + static_cast<size_t>(wi)]) >> bit;
                    if (free_word == 0ULL)
                    {
                        c = (wi + 1) << 6;
                        continue;
                    }
                    const int skip = CountTrailingZeros64(free_word);
                    c += skip;
                    if (c > limit)
                        return -1;
                    if (mn_span == 1 || IsRowRangeFree(r, c, mn_span))
                        return c;
                    // Jump past the first occupied bit inside [c, c + mn_span).
                    int next = c + 1;
                    while (next < c + mn_span && !IsCellOccupied(r, next))
                        ++next;
                    c = next + 1;
                }
                return -1;
            }

            int FindFirstFreeSlotInRows(int r, int start_mn, int mj_span, int mn_span)
            {
                const int limit = minor_count - mn_span;
                if (start_mn > limit)
                    return -1;
                if (r >= major_count)
                    return start_mn;
                if (row_free_count[static_cast<size_t>(r)] < mn_span)
                    return -1;
                start_mn = std::max(start_mn, row_first_free[static_cast<size_t>(r)]);
                if (mn_span > 1 && GetRowMaxRun(r) < mn_span)
                    return -1;

                int c = start_mn;
                while (c <= limit)
                {
                    c = FindFirstFreeCol(r, c, mn_span);
                    if (c < 0)
                        return -1;
                    if (mj_span == 1 || IsRectFree(r, c, mj_span, mn_span))
                        return c;
                    ++c;
                }
                return -1;
            }
        };

        // ---- Item state ----

        struct GridItem
        {
            Element* element = nullptr;
            Box box;

            GridLineSpec raw_col_start, raw_col_end;
            GridLineSpec raw_row_start, raw_row_end;

            int col_start = 0, col_end = 1;
            int row_start = 0, row_end = 1;

            SelfAlign align_self = SelfAlign::Normal;
            SelfAlign justify_self = SelfAlign::Normal;

            bool has_min_content_w = false;
            bool has_max_content_w = false;
            float cached_min_content_w = 0.f;
            float cached_max_content_w = 0.f;

            bool cached_height_valid = false;
            float cached_height_inner_w = -2.f;
            float cached_height_inner_h = -2.f;
            float cached_height_value = 0.f;
            UniquePtr<LayoutBox> cached_height_lb;

            float area_x = 0.f, area_y = 0.f, area_w = 0.f, area_h = 0.f;
            float used_w = 0.f, used_h = 0.f;
            float offset_x = 0.f, offset_y = 0.f;
            float baseline_top = -FLT_MAX;
            bool auto_margin_l = false, auto_margin_r = false;
            bool auto_margin_t = false, auto_margin_b = false;
            float margin_l = 0.f, margin_r = 0.f, margin_t = 0.f, margin_b = 0.f;
            float h_pb = 0.f, v_pb = 0.f;
        };

        // ---- Item sizing helpers ----

        bool HasExplicitMinSize(Element* element, bool horizontal)
        {
            const PropertyId id = horizontal ? PropertyId::MinWidth : PropertyId::MinHeight;
            return element->GetStyle()->GetLocalPropertyWithResolvedVariables(id) != nullptr;
        }

        void ComputeItemEdges(const ComputedValues& computed, float area_w, float& margin_l, float& margin_r, float& margin_t, float& margin_b,
            float& h_pb, float& v_pb, bool& auto_ml, bool& auto_mr, bool& auto_mt, bool& auto_mb)
        {
            const float cb_w = std::max(0.f, area_w);
            auto_ml = (computed.margin_left().type == Style::Margin::Auto);
            auto_mr = (computed.margin_right().type == Style::Margin::Auto);
            auto_mt = (computed.margin_top().type == Style::Margin::Auto);
            auto_mb = (computed.margin_bottom().type == Style::Margin::Auto);

            margin_l = auto_ml ? 0.f : Rml::ResolveValue(computed.margin_left(), cb_w);
            margin_r = auto_mr ? 0.f : Rml::ResolveValue(computed.margin_right(), cb_w);
            margin_t = auto_mt ? 0.f : Rml::ResolveValue(computed.margin_top(), cb_w);
            margin_b = auto_mb ? 0.f : Rml::ResolveValue(computed.margin_bottom(), cb_w);

            const float pad_l = std::max(0.f, Rml::ResolveValue(computed.padding_left(), cb_w));
            const float pad_r = std::max(0.f, Rml::ResolveValue(computed.padding_right(), cb_w));
            const float pad_t = std::max(0.f, Rml::ResolveValue(computed.padding_top(), cb_w));
            const float pad_b = std::max(0.f, Rml::ResolveValue(computed.padding_bottom(), cb_w));

            const float brd_l = std::max(0.f, computed.border_left_width());
            const float brd_r = std::max(0.f, computed.border_right_width());
            const float brd_t = std::max(0.f, computed.border_top_width());
            const float brd_b = std::max(0.f, computed.border_bottom_width());

            h_pb = pad_l + pad_r + brd_l + brd_r;
            v_pb = pad_t + pad_b + brd_t + brd_b;
        }

        float AdjustForBoxSizing(float size, float pb, Style::BoxSizing sizing)
        {
            if (size < 0.f || size >= FLT_MAX * 0.5f)
                return size;
            return sizing == Style::BoxSizing::BorderBox ? std::max(0.f, size - pb) : size;
        }

        float GetIntrinsicWidth(Element* element, bool is_min_content);

        float MeasureElementWidth(Element* element, bool is_min_content, float containing_w, float containing_h, bool ignore_specified_width = false)
        {
            const ComputedValues& computed = element->GetComputedValues();
            float margin_l = 0.f, margin_r = 0.f, margin_t = 0.f, margin_b = 0.f, h_pb = 0.f, v_pb = 0.f;
            bool aml = false, amr = false, amt = false, amb = false;
            const float base_w = containing_w >= 0.f ? containing_w : 0.f;
            ComputeItemEdges(computed, base_w, margin_l, margin_r, margin_t, margin_b, h_pb, v_pb, aml, amr, amt, amb);

            const float min_w = AdjustForBoxSizing(Rml::ResolveValueOr(computed.min_width(), base_w, 0.f), h_pb, computed.box_sizing());
            const float max_w = AdjustForBoxSizing(Rml::ResolveValueOr(computed.max_width(), base_w, FLT_MAX), h_pb, computed.box_sizing());
            const float eff_max = std::max(min_w, max_w);

            if (!ignore_specified_width)
            {
                float raw_w = -1.f;
                if (computed.width().type == Style::LengthPercentageAuto::Length)
                    raw_w = computed.width().value;
                else if (computed.width().type == Style::LengthPercentageAuto::Percentage && containing_w >= 0.f)
                    raw_w = computed.width().value * 0.01f * containing_w;
                else if (computed.width().type == Style::LengthPercentageAuto::Calc && containing_w >= 0.f)
                {
                    float resolved = Rml::ResolveValueOr(computed.width(), containing_w, -1.f);
                    if (resolved >= 0.f)
                        raw_w = resolved;
                }

                if (raw_w >= 0.f)
                {
                    float content_w = AdjustForBoxSizing(raw_w, h_pb, computed.box_sizing());
                    return std::clamp(content_w, min_w, eff_max) + h_pb + margin_l + margin_r;
                }
            }

            const bool can_cache = !ignore_specified_width && g_measure_cache != nullptr &&
                computed.width().type != Style::LengthPercentageAuto::Percentage &&
                computed.width().type != Style::LengthPercentageAuto::Calc;
            if (can_cache)
            {
                const auto& map = is_min_content ? g_measure_cache->min_content_w : g_measure_cache->max_content_w;
                if (auto it = map.find(element); it != map.end())
                    return std::clamp(it->second, min_w, eff_max) + h_pb + margin_l + margin_r;
            }

            const Style::Display display = computed.display();
            float measured = 0.f;
            if (element->GetNumChildren(true) > 0 || element->IsReplaced())
            {
                ScopedMeasureDepth guard;
                if (guard.allowed)
                {
                    if (display == Style::Display::Grid || display == Style::Display::InlineGrid)
                    {
                        measured = GetIntrinsicWidth(element, is_min_content);
                    }
                    else if (!is_min_content)
                    {
                        if (display == Style::Display::Flex || display == Style::Display::InlineFlex)
                            measured = Rml::FlexFormattingContext::GetMaxContentSize(element).x;
                        else
                        {
                            const Vector2f cb(containing_w >= 0.f ? containing_w : 10000.f, containing_h >= 0.f ? containing_h : 10000.f);
                            measured = LayoutDetails::GetShrinkToFitWidth(element, cb);
                        }
                    }
                    else
                    {
                        // Format inside a 0-width box so lines break at every opportunity; visible overflow gives the longest unbreakable run.
                        Box probe;
                        LayoutDetails::BuildBox(probe, Vector2f(std::max(0.f, base_w), std::max(0.f, containing_h)), element, Rml::BuildBoxMode::UnalignedBlock);
                        probe.SetContent(Vector2f(0.f, probe.GetSize().y));
                        RootBox root(Vector2f(std::max(0.f, base_w), std::max(0.f, containing_h)));
                        UniquePtr<LayoutBox> lb = FormattingContext::FormatIndependent(&root, element, &probe, FormattingContextType::Block);
                        if (lb)
                            measured = std::max(0.f, lb->GetVisibleOverflowSize().x - h_pb);
                    }
                }
            }

            if (can_cache)
            {
                auto& map = is_min_content ? g_measure_cache->min_content_w : g_measure_cache->max_content_w;
                map[element] = measured;
            }

            measured = std::clamp(measured, min_w, eff_max);
            return measured + h_pb + margin_l + margin_r;
        }

        float GetItemMinContentW(GridItem& item, float cb_w, float cb_h)
        {
            if (!item.has_min_content_w)
            {
                item.cached_min_content_w = MeasureElementWidth(item.element, true, cb_w, cb_h);
                item.has_min_content_w = true;
            }
            return item.cached_min_content_w;
        }

        float GetItemMaxContentW(GridItem& item, float cb_w, float cb_h)
        {
            if (!item.has_max_content_w)
            {
                item.cached_max_content_w = MeasureElementWidth(item.element, false, cb_w, cb_h);
                item.has_max_content_w = true;
            }
            return item.cached_max_content_w;
        }

        float GetItemMinContributionW(GridItem& item, float cb_w, float cb_h)
        {
            const ComputedValues& computed = item.element->GetComputedValues();
            if (LayoutDetails::IsScrollContainer(computed.overflow_x(), computed.overflow_y()))
            {
                float ml = 0.f, mr = 0.f, mt = 0.f, mb = 0.f, h_pb = 0.f, v_pb = 0.f;
                bool aml = false, amr = false, amt = false, amb = false;
                ComputeItemEdges(computed, std::max(0.f, cb_w), ml, mr, mt, mb, h_pb, v_pb, aml, amr, amt, amb);
                const float min_w = AdjustForBoxSizing(Rml::ResolveValueOr(computed.min_width(), std::max(0.f, cb_w), 0.f), h_pb, computed.box_sizing());
                return min_w + h_pb + ml + mr;
            }
            if (HasExplicitMinSize(item.element, true))
            {
                float ml = 0.f, mr = 0.f, mt = 0.f, mb = 0.f, h_pb = 0.f, v_pb = 0.f;
                bool aml = false, amr = false, amt = false, amb = false;
                ComputeItemEdges(computed, std::max(0.f, cb_w), ml, mr, mt, mb, h_pb, v_pb, aml, amr, amt, amb);
                const float min_w = AdjustForBoxSizing(Rml::ResolveValueOr(computed.min_width(), std::max(0.f, cb_w), 0.f), h_pb, computed.box_sizing());
                return min_w + h_pb + ml + mr;
            }
            if (computed.width().type == Style::LengthPercentageAuto::Length)
            {
                const float specified = GetItemMinContentW(item, cb_w, cb_h);
                const float content = MeasureElementWidth(item.element, true, cb_w, cb_h, true);
                return std::min(specified, content);
            }
            return GetItemMinContentW(item, cb_w, cb_h);
        }

        float MeasureItemOuterHeight(GridItem& item, ContainerBox* grid_container_box, float inner_w, float cb_w, float cb_h, bool definite_h)
        {
            const ComputedValues& computed = item.element->GetComputedValues();
            float ml = 0.f, mr = 0.f, mt = 0.f, mb = 0.f, h_pb = 0.f, v_pb = 0.f;
            bool aml = false, amr = false, amt = false, amb = false;
            ComputeItemEdges(computed, std::max(0.f, cb_w), ml, mr, mt, mb, h_pb, v_pb, aml, amr, amt, amb);

            const float h_base = definite_h ? std::max(0.f, cb_h) : 0.f;
            const float min_h = (computed.min_height().type == Style::LengthPercentage::Percentage && !definite_h)
                ? 0.f
                : AdjustForBoxSizing(Rml::ResolveValueOr(computed.min_height(), h_base, 0.f), v_pb, computed.box_sizing());
            const float max_h = (computed.max_height().type == Style::LengthPercentage::Percentage && !definite_h)
                ? FLT_MAX
                : AdjustForBoxSizing(Rml::ResolveValueOr(computed.max_height(), h_base, FLT_MAX), v_pb, computed.box_sizing());
            const float eff_max = std::max(min_h, max_h);

            float content_h = -1.f;
            if (computed.height().type == Style::LengthPercentageAuto::Length)
                content_h = AdjustForBoxSizing(computed.height().value, v_pb, computed.box_sizing());
            else if (computed.height().type == Style::LengthPercentageAuto::Percentage && definite_h)
                content_h = AdjustForBoxSizing(computed.height().value * 0.01f * cb_h, v_pb, computed.box_sizing());

            if (content_h >= 0.f)
                return std::clamp(content_h, min_h, eff_max) + v_pb + mt + mb;

            const float clamped_w = std::max(0.f, inner_w);
            if (item.cached_height_valid && std::abs(item.cached_height_inner_w - clamped_w) <= 0.01f)
                return item.cached_height_value;

            float measured = 0.f;
            UniquePtr<LayoutBox> measured_lb;
            if (item.element->GetNumChildren(true) > 0 || item.element->IsReplaced())
            {
                ScopedMeasureDepth guard;
                if (guard.allowed)
                {
                    Box probe = item.box;
                    probe.SetContent(Vector2f(clamped_w, -1.f));
                    measured_lb = FormattingContext::FormatIndependent(grid_container_box, item.element, &probe, FormattingContextType::Block);
                    measured = std::max(0.f, item.element->GetBox().GetSize().y);
                }
            }
            const float outer = std::clamp(measured, min_h, eff_max) + v_pb + mt + mb;
            item.cached_height_valid = true;
            item.cached_height_inner_w = clamped_w;
            item.cached_height_inner_h = measured;
            item.cached_height_value = outer;
            item.cached_height_lb = std::move(measured_lb);
            return outer;
        }

        // ---- Track Sizing Algorithm (CSS Grid §12.3-12.8) ----

        float SumTrackRange(const std::vector<Track>& tracks, int start, int end, float gap, bool use_growth)
        {
            float sum = 0.f;
            int active = 0;
            for (int t = start; t < end; ++t)
            {
                const Track& tr = tracks[static_cast<size_t>(t)];
                if (tr.collapsed)
                    continue;
                sum += use_growth ? (tr.growth_limit >= kInfinity * 0.5f ? tr.base_size : tr.growth_limit) : tr.base_size;
                ++active;
            }
            if (active > 1)
                sum += gap * static_cast<float>(active - 1);
            return sum;
        }

        void DistributeExtraSpace(std::vector<Track>& tracks, int start, int end, float extra, bool to_growth, bool allow_inf_growth,
            bool (*matches)(const TrackSize&))
        {
            if (extra <= 0.f)
                return;

            std::vector<int> affected;
            affected.reserve(static_cast<size_t>(end - start));
            for (int t = start; t < end; ++t)
            {
                Track& tr = tracks[static_cast<size_t>(t)];
                if (!tr.collapsed && matches(tr.spec))
                    affected.push_back(t);
            }
            if (affected.empty())
                return;

            for (int t : affected)
            {
                Track& tr = tracks[static_cast<size_t>(t)];
                tr.item_incurred_increase = 0.f;
            }

            float remaining = extra;
            // Water-fill up to each track's growth_limit first (when distributing to base_size).
            if (!to_growth)
            {
                std::vector<int> active = affected;
                while (!active.empty() && remaining > 0.f)
                {
                    const float share = remaining / static_cast<float>(active.size());
                    int capped_count = 0;
                    for (int t : active)
                    {
                        const Track& tr = tracks[static_cast<size_t>(t)];
                        const float room = (tr.growth_limit >= kInfinity * 0.5f) ? kInfinity : std::max(0.f, tr.growth_limit - tr.base_size - tr.item_incurred_increase);
                        if (room <= share)
                            ++capped_count;
                    }
                    if (capped_count == 0)
                    {
                        for (int t : active)
                            tracks[static_cast<size_t>(t)].item_incurred_increase += share;
                        remaining = 0.f;
                        break;
                    }
                    std::vector<int> next_active;
                    for (int t : active)
                    {
                        Track& tr = tracks[static_cast<size_t>(t)];
                        const float room = (tr.growth_limit >= kInfinity * 0.5f) ? kInfinity : std::max(0.f, tr.growth_limit - tr.base_size - tr.item_incurred_increase);
                        if (room <= share)
                        {
                            tr.item_incurred_increase += room;
                            remaining -= room;
                        }
                        else
                        {
                            next_active.push_back(t);
                        }
                    }
                    active = std::move(next_active);
                }

                // If free space still remains, grow beyond growth_limit into matching tracks.
                if (remaining > 0.f)
                {
                    const float share = remaining / static_cast<float>(affected.size());
                    for (int t : affected)
                        tracks[static_cast<size_t>(t)].item_incurred_increase += share;
                }

                for (int t : affected)
                {
                    Track& tr = tracks[static_cast<size_t>(t)];
                    tr.planned_increase = std::max(tr.planned_increase, tr.item_incurred_increase);
                }
            }
            else
            {
                std::vector<int> growable;
                growable.reserve(affected.size());
                for (int t : affected)
                {
                    const Track& tr = tracks[static_cast<size_t>(t)];
                    if (allow_inf_growth || tr.growth_limit < kInfinity * 0.5f || tr.infinitely_growable)
                        growable.push_back(t);
                }
                if (growable.empty())
                    growable = affected;
                const float share = remaining / static_cast<float>(growable.size());
                for (int t : growable)
                {
                    Track& tr = tracks[static_cast<size_t>(t)];
                    tr.planned_increase = std::max(tr.planned_increase, share);
                }
            }
        }

        void FlushPlannedIncreases(std::vector<Track>& tracks, bool to_growth)
        {
            for (Track& tr : tracks)
            {
                if (tr.planned_increase > 0.f)
                {
                    if (to_growth)
                    {
                        if (tr.growth_limit >= kInfinity * 0.5f)
                        {
                            tr.growth_limit = tr.base_size + tr.planned_increase;
                            tr.infinitely_growable = true;
                        }
                        else
                        {
                            tr.growth_limit += tr.planned_increase;
                        }
                    }
                    else
                    {
                        tr.base_size += tr.planned_increase;
                    }
                }
                tr.planned_increase = 0.f;
            }
        }

        float ActiveGapTotal(const std::vector<Track>& tracks, float gap)
        {
            int active = 0;
            for (const Track& tr : tracks)
                if (!tr.collapsed)
                    ++active;
            return active > 1 ? gap * static_cast<float>(active - 1) : 0.f;
        }

        void SizeTracks(Element* container, std::vector<Track>& tracks, std::vector<GridItem>& items, bool is_column, float available_size, float gap,
            ContentAlign content_align, ContainerBox* grid_container_box, float cb_w, float cb_h, bool definite_h, bool max_content_mode)
        {
            const int count = static_cast<int>(tracks.size());
            if (count == 0)
                return;

            // §12.4 Initialize track sizes.
            for (Track& tr : tracks)
            {
                tr.planned_increase = 0.f;
                tr.item_incurred_increase = 0.f;
                tr.infinitely_growable = false;
                if (tr.collapsed)
                {
                    tr.base_size = 0.f;
                    tr.growth_limit = 0.f;
                    tr.final_size = 0.f;
                    continue;
                }
                if (tr.spec.IsFixedMin())
                    tr.base_size = (tr.spec.min_b.kind == TrackBreadth::Kind::Percent && available_size < 0.f)
                        ? 0.f
                        : ResolveBreadth(container, tr.spec.min_b, available_size);
                else
                    tr.base_size = 0.f;

                if (tr.spec.IsFixedMax())
                    tr.growth_limit = (tr.spec.max_b.kind == TrackBreadth::Kind::Percent && available_size < 0.f)
                        ? kInfinity
                        : ResolveBreadth(container, tr.spec.max_b, available_size);
                else
                    tr.growth_limit = kInfinity;

                if (tr.growth_limit < tr.base_size)
                    tr.growth_limit = tr.base_size;
            }

            // Build item indices split into span == 1 and span >= 2 (sorted by span for O(n log n)).
            std::vector<int> single_items;
            std::vector<std::pair<int, int>> span_items;
            single_items.reserve(items.size());
            for (int i = 0; i < static_cast<int>(items.size()); ++i)
            {
                const GridItem& it = items[static_cast<size_t>(i)];
                const int s = is_column ? it.col_start : it.row_start;
                const int e = is_column ? it.col_end : it.row_end;
                const int span = e - s;
                if (span <= 0)
                    continue;
                if (span == 1)
                    single_items.push_back(i);
                else
                    span_items.push_back({span, i});
            }
            std::sort(span_items.begin(), span_items.end());

            auto item_contribution = [&](GridItem& it, int mode) -> float {
                // mode: 0 = min contribution, 1 = min-content, 2 = max-content
                if (is_column)
                {
                    if (mode == 0)
                        return GetItemMinContributionW(it, cb_w, cb_h);
                    if (mode == 1)
                        return GetItemMinContentW(it, cb_w, cb_h);
                    return GetItemMaxContentW(it, cb_w, cb_h);
                }
                const ComputedValues& cc = it.element->GetComputedValues();
                const float h_edges = it.h_pb + it.margin_l + it.margin_r;
                float inner_w = std::max(0.f, it.area_w - h_edges);
                if (cc.width().type == Style::LengthPercentageAuto::Length)
                {
                    const float min_w = AdjustForBoxSizing(Rml::ResolveValueOr(cc.min_width(), it.area_w, 0.f), it.h_pb, cc.box_sizing());
                    const float max_w = AdjustForBoxSizing(Rml::ResolveValueOr(cc.max_width(), it.area_w, FLT_MAX), it.h_pb, cc.box_sizing());
                    inner_w = std::clamp(AdjustForBoxSizing(cc.width().value, it.h_pb, cc.box_sizing()), min_w, std::max(min_w, max_w));
                }
                else if (cc.width().type == Style::LengthPercentageAuto::Percentage)
                {
                    const float min_w = AdjustForBoxSizing(Rml::ResolveValueOr(cc.min_width(), it.area_w, 0.f), it.h_pb, cc.box_sizing());
                    const float max_w = AdjustForBoxSizing(Rml::ResolveValueOr(cc.max_width(), it.area_w, FLT_MAX), it.h_pb, cc.box_sizing());
                    inner_w = std::clamp(AdjustForBoxSizing(cc.width().value * 0.01f * it.area_w, it.h_pb, cc.box_sizing()), min_w, std::max(min_w, max_w));
                }
                return MeasureItemOuterHeight(it, grid_container_box, inner_w, cb_w, cb_h, definite_h);
            };

            auto is_intrinsic_min = [](const TrackSize& ts) { return ts.HasIntrinsicMin(); };
            auto is_content_min = [](const TrackSize& ts) {
                return ts.min_b.kind == TrackBreadth::Kind::MinContent || ts.min_b.kind == TrackBreadth::Kind::MaxContent;
            };
            auto is_maxcontent_min = [](const TrackSize& ts) { return ts.min_b.kind == TrackBreadth::Kind::MaxContent; };
            auto is_intrinsic_max = [](const TrackSize& ts) { return ts.HasIntrinsicMax(); };
            auto is_maxcontent_max = [](const TrackSize& ts) { return ts.max_b.kind == TrackBreadth::Kind::MaxContent; };

            // §12.5 Resolve intrinsic track sizes for single-track items first.
            for (int idx : single_items)
            {
                GridItem& it = items[static_cast<size_t>(idx)];
                const int t = is_column ? it.col_start : it.row_start;
                if (t < 0 || t >= count)
                    continue;
                Track& tr = tracks[static_cast<size_t>(t)];
                if (tr.collapsed)
                    continue;
                if (tr.spec.IsFixedMin() && tr.spec.IsFixedMax())
                    continue;
                if (tr.spec.IsFixedMin() && tr.spec.IsFlex())
                    continue;

                if (tr.spec.min_b.kind == TrackBreadth::Kind::Auto)
                    tr.base_size = std::max(tr.base_size, item_contribution(it, 0));
                else if (tr.spec.min_b.kind == TrackBreadth::Kind::MinContent)
                    tr.base_size = std::max(tr.base_size, item_contribution(it, 1));
                else if (tr.spec.min_b.kind == TrackBreadth::Kind::MaxContent)
                    tr.base_size = std::max(tr.base_size, item_contribution(it, 2));

                if (tr.spec.max_b.kind == TrackBreadth::Kind::MinContent)
                {
                    const float c = item_contribution(it, 1);
                    tr.growth_limit = (tr.growth_limit >= kInfinity * 0.5f) ? c : std::max(tr.growth_limit, c);
                }
                else if (tr.spec.max_b.kind == TrackBreadth::Kind::MaxContent || tr.spec.max_b.kind == TrackBreadth::Kind::Auto)
                {
                    const float c = item_contribution(it, 2);
                    tr.growth_limit = (tr.growth_limit >= kInfinity * 0.5f) ? c : std::max(tr.growth_limit, c);
                }
            }

            for (Track& tr : tracks)
                if (!tr.collapsed && tr.growth_limit < tr.base_size)
                    tr.growth_limit = tr.base_size;

            // §12.5 Resolve intrinsic track sizes for spanning items grouped by span.
            if (!span_items.empty())
            {
                std::vector<int> pref_intrinsic_min(static_cast<size_t>(count) + 1, 0);
                std::vector<int> pref_content_min(static_cast<size_t>(count) + 1, 0);
                std::vector<int> pref_maxcontent_min(static_cast<size_t>(count) + 1, 0);
                std::vector<int> pref_intrinsic_max(static_cast<size_t>(count) + 1, 0);
                std::vector<int> pref_maxcontent_max(static_cast<size_t>(count) + 1, 0);
                for (int t = 0; t < count; ++t)
                {
                    const Track& tr = tracks[static_cast<size_t>(t)];
                    const size_t next = static_cast<size_t>(t + 1);
                    const size_t cur = static_cast<size_t>(t);
                    const bool active = !tr.collapsed;
                    pref_intrinsic_min[next] = pref_intrinsic_min[cur] + (active && is_intrinsic_min(tr.spec) ? 1 : 0);
                    pref_content_min[next] = pref_content_min[cur] + (active && is_content_min(tr.spec) ? 1 : 0);
                    pref_maxcontent_min[next] = pref_maxcontent_min[cur] + (active && is_maxcontent_min(tr.spec) ? 1 : 0);
                    pref_intrinsic_max[next] = pref_intrinsic_max[cur] + (active && is_intrinsic_max(tr.spec) ? 1 : 0);
                    pref_maxcontent_max[next] = pref_maxcontent_max[cur] + (active && is_maxcontent_max(tr.spec) ? 1 : 0);
                }

                int span_work = 0;
                size_t group_begin = 0;
                while (group_begin < span_items.size() && span_work < kMaxSpanUpdates)
                {
                    const int cur_span = span_items[group_begin].first;
                    size_t group_end = group_begin;
                    while (group_end < span_items.size() && span_items[group_end].first == cur_span)
                        ++group_end;

                    auto run_phase = [&](int contrib_mode, bool to_growth, bool (*pred)(const TrackSize&), const std::vector<int>& prefix) {
                        if (prefix[static_cast<size_t>(count)] == 0)
                            return;
                        for (size_t gi = group_begin; gi < group_end && span_work < kMaxSpanUpdates; ++gi)
                        {
                            GridItem& it = items[static_cast<size_t>(span_items[gi].second)];
                            const int s = std::clamp(is_column ? it.col_start : it.row_start, 0, count);
                            const int e = std::clamp(is_column ? it.col_end : it.row_end, s, count);
                            if (e <= s || prefix[static_cast<size_t>(e)] == prefix[static_cast<size_t>(s)])
                                continue;
                            const float c = item_contribution(it, contrib_mode);
                            const float cur = SumTrackRange(tracks, s, e, gap, to_growth);
                            const float extra = c - cur;
                            if (extra > 0.f)
                                DistributeExtraSpace(tracks, s, e, extra, to_growth, true, pred);
                            span_work += (e - s);
                        }
                        FlushPlannedIncreases(tracks, to_growth);
                    };

                    run_phase(0, false, is_intrinsic_min, pref_intrinsic_min);
                    run_phase(1, false, is_content_min, pref_content_min);
                    run_phase(2, false, is_maxcontent_min, pref_maxcontent_min);
                    for (Track& tr : tracks)
                        if (!tr.collapsed && tr.growth_limit < tr.base_size)
                            tr.growth_limit = tr.base_size;
                    run_phase(1, true, is_intrinsic_max, pref_intrinsic_max);
                    run_phase(2, true, is_maxcontent_max, pref_maxcontent_max);

                    group_begin = group_end;
                }
            }

            // Convert remaining infinite growth limits to base_size.
            for (Track& tr : tracks)
            {
                if (!tr.collapsed && tr.growth_limit >= kInfinity * 0.5f)
                    tr.growth_limit = tr.base_size;
                if (!tr.collapsed && tr.growth_limit < tr.base_size)
                    tr.growth_limit = tr.base_size;
            }

            const float total_gaps = ActiveGapTotal(tracks, gap);

            // §12.6 Maximize tracks.
            if (max_content_mode || available_size < 0.f)
            {
                for (Track& tr : tracks)
                    if (!tr.collapsed && !tr.spec.IsFlex())
                        tr.base_size = tr.growth_limit;
            }
            else
            {
                float base_sum = 0.f;
                std::vector<int> growable;
                for (int t = 0; t < count; ++t)
                {
                    const Track& tr = tracks[static_cast<size_t>(t)];
                    if (tr.collapsed)
                        continue;
                    base_sum += tr.base_size;
                    if (!tr.spec.IsFlex() && tr.growth_limit > tr.base_size)
                        growable.push_back(t);
                }
                float free_space = available_size - base_sum - total_gaps;
                if (free_space > 0.f && !growable.empty())
                {
                    std::sort(growable.begin(), growable.end(), [&](int a, int b) {
                        const float ra = tracks[static_cast<size_t>(a)].growth_limit - tracks[static_cast<size_t>(a)].base_size;
                        const float rb = tracks[static_cast<size_t>(b)].growth_limit - tracks[static_cast<size_t>(b)].base_size;
                        return ra < rb;
                    });
                    for (size_t i = 0; i < growable.size() && free_space > 0.f; ++i)
                    {
                        Track& tr = tracks[static_cast<size_t>(growable[i])];
                        const float room = tr.growth_limit - tr.base_size;
                        const float share = free_space / static_cast<float>(growable.size() - i);
                        const float add = std::min(room, share);
                        tr.base_size += add;
                        free_space -= add;
                    }
                }
            }

            // §12.7 Expand flexible tracks.
            std::vector<int> flex_indices;
            float non_flex_sum = 0.f;
            float flex_sum = 0.f;
            for (int t = 0; t < count; ++t)
            {
                const Track& tr = tracks[static_cast<size_t>(t)];
                if (tr.collapsed)
                    continue;
                if (tr.spec.IsFlex() && tr.spec.max_b.flex > 0.f)
                {
                    flex_indices.push_back(t);
                    flex_sum += tr.spec.max_b.flex;
                }
                else
                {
                    non_flex_sum += tr.base_size;
                }
            }

            if (!flex_indices.empty())
            {
                float fr_size = 0.f;
                if (available_size < 0.f || max_content_mode)
                {
                    // Indefinite container: choose fr size so every flex track holds its base_size.
                    for (int t : flex_indices)
                    {
                        const Track& tr = tracks[static_cast<size_t>(t)];
                        fr_size = std::max(fr_size, tr.base_size / tr.spec.max_b.flex);
                    }
                    for (int t : flex_indices)
                    {
                        Track& tr = tracks[static_cast<size_t>(t)];
                        tr.final_size = std::max(tr.base_size, fr_size * tr.spec.max_b.flex);
                    }
                }
                else
                {
                    // Definite container: sort by base_size / flex descending so freezing is a single O(T) pass.
                    std::sort(flex_indices.begin(), flex_indices.end(), [&](int a, int b) {
                        const float ra = tracks[static_cast<size_t>(a)].base_size / tracks[static_cast<size_t>(a)].spec.max_b.flex;
                        const float rb = tracks[static_cast<size_t>(b)].base_size / tracks[static_cast<size_t>(b)].spec.max_b.flex;
                        return ra > rb;
                    });
                    float leftover = available_size - non_flex_sum - total_gaps;
                    float active_flex = flex_sum;
                    size_t frozen_end = 0;
                    while (frozen_end < flex_indices.size())
                    {
                        const float denom = std::max(1.f, active_flex);
                        fr_size = std::max(0.f, leftover / denom);
                        const Track& tr = tracks[static_cast<size_t>(flex_indices[frozen_end])];
                        const float ratio = tr.base_size / tr.spec.max_b.flex;
                        if (ratio > fr_size)
                        {
                            leftover -= tr.base_size;
                            active_flex -= tr.spec.max_b.flex;
                            ++frozen_end;
                        }
                        else
                        {
                            break;
                        }
                    }
                    for (size_t i = 0; i < frozen_end; ++i)
                    {
                        Track& tr = tracks[static_cast<size_t>(flex_indices[i])];
                        tr.final_size = tr.base_size;
                    }
                    for (size_t i = frozen_end; i < flex_indices.size(); ++i)
                    {
                        Track& tr = tracks[static_cast<size_t>(flex_indices[i])];
                        tr.final_size = std::max(tr.base_size, fr_size * tr.spec.max_b.flex);
                    }
                }
            }

            for (Track& tr : tracks)
            {
                if (tr.collapsed)
                    tr.final_size = 0.f;
                else if (!tr.spec.IsFlex() || tr.spec.max_b.flex <= 0.f)
                    tr.final_size = tr.base_size;
            }

            // §12.8 Stretch auto-max tracks when content alignment is stretch or normal.
            if (available_size >= 0.f && !max_content_mode &&
                (content_align == ContentAlign::Stretch || content_align == ContentAlign::Normal))
            {
                float used_sum = 0.f;
                int auto_count = 0;
                for (const Track& tr : tracks)
                {
                    if (tr.collapsed)
                        continue;
                    used_sum += tr.final_size;
                    if (tr.spec.IsAutoMax())
                        ++auto_count;
                }
                const float remaining = available_size - used_sum - total_gaps;
                if (remaining > 0.f && auto_count > 0)
                {
                    const float add = remaining / static_cast<float>(auto_count);
                    for (Track& tr : tracks)
                        if (!tr.collapsed && tr.spec.IsAutoMax())
                            tr.final_size += add;
                }
            }
        }

        // Computes final track offsets and returns the total spanned content size (sum of tracks + base gaps).
        float LayoutTrackOffsets(std::vector<Track>& tracks, float available_size, float gap, ContentAlign align)
        {
            float sum = 0.f;
            int active_count = 0;
            for (const Track& tr : tracks)
            {
                if (!tr.collapsed)
                {
                    sum += tr.final_size;
                    ++active_count;
                }
            }
            const float total_gaps = active_count > 1 ? gap * static_cast<float>(active_count - 1) : 0.f;
            const float used = sum + total_gaps;

            float start_offset = 0.f;
            float extra_gap = 0.f;
            if (available_size >= 0.f && available_size > used && active_count > 0)
            {
                const float free_space = available_size - used;
                switch (align)
                {
                case ContentAlign::End: start_offset = free_space; break;
                case ContentAlign::Center: start_offset = 0.5f * free_space; break;
                case ContentAlign::SpaceBetween:
                    if (active_count > 1)
                        extra_gap = free_space / static_cast<float>(active_count - 1);
                    break;
                case ContentAlign::SpaceAround:
                {
                    const float step = free_space / static_cast<float>(active_count);
                    start_offset = 0.5f * step;
                    extra_gap = step;
                    break;
                }
                case ContentAlign::SpaceEvenly:
                {
                    const float step = free_space / static_cast<float>(active_count + 1);
                    start_offset = step;
                    extra_gap = step;
                    break;
                }
                case ContentAlign::Start:
                case ContentAlign::Stretch:
                case ContentAlign::Normal: break;
                }
            }

            float cursor = start_offset;
            bool placed_any = false;
            for (Track& tr : tracks)
            {
                if (tr.collapsed)
                {
                    tr.offset = cursor;
                    continue;
                }
                if (placed_any)
                    cursor += gap + extra_gap;
                tr.offset = cursor;
                cursor += tr.final_size;
                placed_any = true;
            }
            return used;
        }

        void GetAreaSpan(const std::vector<Track>& tracks, int start, int end, float fallback_size, float& out_start, float& out_size)
        {
            const int count = static_cast<int>(tracks.size());
            if (count == 0)
            {
                out_start = 0.f;
                out_size = fallback_size;
                return;
            }
            start = std::clamp(start, 0, count - 1);
            end = std::clamp(end, start + 1, count);
            out_start = tracks[static_cast<size_t>(start)].offset;
            const Track& last = tracks[static_cast<size_t>(end - 1)];
            out_size = std::max(0.f, (last.offset + last.final_size) - out_start);
        }

        float LineCoordinate(const std::vector<Track>& tracks, int line_index, float content_offset, float content_size)
        {
            const int count = static_cast<int>(tracks.size());
            if (count == 0 || line_index <= 0)
                return content_offset;
            if (line_index >= count)
                return content_offset + content_size;
            return content_offset + tracks[static_cast<size_t>(line_index)].offset;
        }

        // ---- Auto-placement (CSS Grid §8.5) ----

        void PlaceItems(std::vector<GridItem>& items, const TemplateAreas& areas, const AutoFlow& flow, int& col_count, int& row_count,
            int& explicit_col_start, int& explicit_row_start, int explicit_cols, int explicit_rows)
        {
            const bool col_flow = flow.column;
            const bool dense = flow.dense;

            const int exp_major = col_flow ? explicit_cols : explicit_rows;
            const int exp_minor = col_flow ? explicit_rows : explicit_cols;

            struct RawPlacement
            {
                AxisPlacement major;
                AxisPlacement minor;
            };

            std::vector<RawPlacement> raw(items.size());
            int min_major = 0;
            int min_minor = 0;
            int max_major = exp_major;
            int max_minor = exp_minor;

            for (size_t i = 0; i < items.size(); ++i)
            {
                const GridItem& it = items[i];
                const AxisPlacement col_p = ResolveAxisPlacement(it.raw_col_start, it.raw_col_end, explicit_cols, areas, false);
                const AxisPlacement row_p = ResolveAxisPlacement(it.raw_row_start, it.raw_row_end, explicit_rows, areas, true);
                raw[i].major = col_flow ? col_p : row_p;
                raw[i].minor = col_flow ? row_p : col_p;

                if (raw[i].major.definite)
                {
                    min_major = std::min(min_major, raw[i].major.start);
                    max_major = std::max(max_major, raw[i].major.end);
                }
                if (raw[i].minor.definite)
                {
                    min_minor = std::min(min_minor, raw[i].minor.start);
                    max_minor = std::max(max_minor, raw[i].minor.end);
                }
                else
                {
                    max_minor = std::max(max_minor, raw[i].minor.span);
                }
            }

            // Shift origin so all definite indices are >= 0 and total span <= kMaxTracks.
            const int shift_major = std::clamp(-min_major, 0, std::max(0, kMaxTracks - 1));
            const int shift_minor = std::clamp(-min_minor, 0, std::max(0, kMaxTracks - 1));

            int minor_count = std::clamp(max_minor + shift_minor, 1, kMaxTracks);
            int major_count = std::clamp(std::max(exp_major + shift_major, max_major + shift_major), 1, kMaxTracks);

            // Clamp spans to minor_count / kMaxTracks before occupancy placement.
            for (RawPlacement& rp : raw)
            {
                if (rp.major.definite)
                {
                    rp.major.start = std::clamp(rp.major.start + shift_major, 0, kMaxTracks - 1);
                    rp.major.end = std::clamp(rp.major.end + shift_major, rp.major.start + 1, kMaxTracks);
                    rp.major.span = rp.major.end - rp.major.start;
                    major_count = std::max(major_count, rp.major.end);
                }
                else
                {
                    rp.major.span = std::clamp(rp.major.span, 1, kMaxTracks);
                }

                if (rp.minor.definite)
                {
                    rp.minor.start = std::clamp(rp.minor.start + shift_minor, 0, kMaxTracks - 1);
                    rp.minor.end = std::clamp(rp.minor.end + shift_minor, rp.minor.start + 1, kMaxTracks);
                    rp.minor.span = rp.minor.end - rp.minor.start;
                    minor_count = std::max(minor_count, rp.minor.end);
                }
                else
                {
                    rp.minor.span = std::clamp(rp.minor.span, 1, minor_count);
                }
            }

            OccupancyGrid occ;
            occ.Init(minor_count);
            occ.EnsureRows(std::min(major_count, kMaxTracks));

            auto store_item = [&](size_t idx, int mj_s, int mj_e, int mn_s, int mn_e) {
                mj_s = std::clamp(mj_s, 0, kMaxTracks - 1);
                mj_e = std::clamp(mj_e, mj_s + 1, kMaxTracks);
                mn_s = std::clamp(mn_s, 0, minor_count - 1);
                mn_e = std::clamp(mn_e, mn_s + 1, minor_count);
                GridItem& it = items[idx];
                if (col_flow)
                {
                    it.col_start = mj_s;
                    it.col_end = mj_e;
                    it.row_start = mn_s;
                    it.row_end = mn_e;
                }
                else
                {
                    it.row_start = mj_s;
                    it.row_end = mj_e;
                    it.col_start = mn_s;
                    it.col_end = mn_e;
                }
                major_count = std::max(major_count, mj_e);
                occ.MarkOccupied(mj_s, mn_s, mj_e - mj_s, mn_e - mn_s);
            };

            // Step 1: Place items with definite position on both axes.
            for (size_t i = 0; i < items.size(); ++i)
            {
                if (raw[i].major.definite && raw[i].minor.definite)
                    store_item(i, raw[i].major.start, raw[i].major.end, raw[i].minor.start, raw[i].minor.end);
            }

            // Step 2: Place items with definite major axis and auto minor axis.
            std::vector<int> row_cursor(static_cast<size_t>(std::min(major_count, kMaxTracks)), 0);
            for (size_t i = 0; i < items.size(); ++i)
            {
                if (!raw[i].major.definite || raw[i].minor.definite)
                    continue;
                const int mj_s = raw[i].major.start;
                const int mj_e = raw[i].major.end;
                const int mj_span = mj_e - mj_s;
                const int mn_span = std::clamp(raw[i].minor.span, 1, minor_count);

                if (mj_e > static_cast<int>(row_cursor.size()))
                    row_cursor.resize(static_cast<size_t>(mj_e), 0);

                int start_mn = 0;
                if (!dense)
                {
                    for (int r = mj_s; r < mj_e; ++r)
                        start_mn = std::max(start_mn, row_cursor[static_cast<size_t>(r)]);
                }

                int chosen_mn = -1;
                if (occ.work < kMaxPlacementWork)
                {
                    for (int c = start_mn; c + mn_span <= minor_count; ++c)
                    {
                        if (occ.IsRectFree(mj_s, c, mj_span, mn_span))
                        {
                            chosen_mn = c;
                            break;
                        }
                        if (occ.work >= kMaxPlacementWork)
                            break;
                    }
                }
                if (chosen_mn < 0)
                {
                    // Extend the implicit minor axis instead of overlapping occupied tracks (CSS Grid §8.5 step 2).
                    const int trail_begin = std::max(start_mn, minor_count - mn_span + 1);
                    chosen_mn = minor_count;
                    if (occ.work < kMaxPlacementWork)
                    {
                        for (int c = trail_begin; c < minor_count; ++c)
                        {
                            const int avail_here = minor_count - c;
                            if (occ.IsRectFree(mj_s, c, mj_span, avail_here))
                            {
                                chosen_mn = c;
                                break;
                            }
                            if (occ.work >= kMaxPlacementWork)
                                break;
                        }
                    }
                    chosen_mn = std::clamp(chosen_mn, 0, std::max(0, kMaxTracks - mn_span));
                    if (chosen_mn + mn_span > minor_count)
                        occ.GrowMinor(chosen_mn + mn_span);
                    minor_count = occ.minor_count;
                }

                store_item(i, mj_s, mj_e, chosen_mn, chosen_mn + mn_span);
                if (!dense)
                {
                    for (int r = mj_s; r < mj_e; ++r)
                        row_cursor[static_cast<size_t>(r)] = chosen_mn + mn_span;
                }
            }

            // Step 4: Place remaining items (definite minor + auto major, and auto + auto).
            int cursor_mj = 0;
            int cursor_mn = 0;

            for (size_t i = 0; i < items.size(); ++i)
            {
                if (raw[i].major.definite)
                    continue;

                const int mj_span = std::clamp(raw[i].major.span, 1, kMaxTracks);

                if (raw[i].minor.definite)
                {
                    // Definite minor axis, auto major axis.
                    const int mn_s = raw[i].minor.start;
                    const int mn_e = raw[i].minor.end;
                    const int mn_span = mn_e - mn_s;

                    int start_mj = dense ? 0 : cursor_mj;
                    for (int c = mn_s; c < mn_e; ++c)
                        start_mj = std::max(start_mj, occ.col_first_free[static_cast<size_t>(c)]);
                    start_mj = std::min(start_mj, kMaxTracks - mj_span);

                    int chosen_mj = start_mj;
                    if (occ.work < kMaxPlacementWork)
                    {
                        for (int r = start_mj; r + mj_span <= kMaxTracks; ++r)
                        {
                            if (occ.IsRectFree(r, mn_s, mj_span, mn_span))
                            {
                                chosen_mj = r;
                                break;
                            }
                            chosen_mj = r;
                            if (occ.work >= kMaxPlacementWork)
                                break;
                        }
                    }

                    store_item(i, chosen_mj, chosen_mj + mj_span, mn_s, mn_e);
                    if (!dense)
                    {
                        cursor_mj = chosen_mj;
                        cursor_mn = mn_e;
                        if (cursor_mn >= minor_count)
                        {
                            cursor_mn = 0;
                            cursor_mj = std::min(kMaxTracks - 1, cursor_mj + 1);
                        }
                    }
                }
                else
                {
                    // Auto on both axes.
                    const int mn_span = std::clamp(raw[i].minor.span, 1, minor_count);
                    int r = dense ? occ.first_open_row : cursor_mj;
                    int c = dense ? 0 : cursor_mn;

                    uint32_t hint_key = 0;
                    bool use_hint = false;
                    if (dense)
                    {
                        hint_key = (static_cast<uint32_t>(mn_span) << 16) | static_cast<uint32_t>(mj_span);
                        if (auto it = occ.dense_row_hint.find(hint_key); it != occ.dense_row_hint.end())
                        {
                            r = std::max(r, it->second);
                            use_hint = true;
                        }
                        else if (occ.dense_row_hint.size() < kMaxDenseHints)
                        {
                            use_hint = true;
                        }
                    }

                    if (r + mj_span > kMaxTracks)
                        r = std::max(0, kMaxTracks - mj_span);

                    int chosen_mj = r;
                    int chosen_mn = 0;
                    bool found = false;

                    if (occ.work < kMaxPlacementWork)
                    {
                        for (; r + mj_span <= kMaxTracks; ++r)
                        {
                            const int slot = occ.FindFirstFreeSlotInRows(r, c, mj_span, mn_span);
                            if (slot >= 0)
                            {
                                chosen_mj = r;
                                chosen_mn = slot;
                                found = true;
                                break;
                            }
                            c = 0;
                            if (occ.work >= kMaxPlacementWork)
                                break;
                        }
                    }

                    if (!found)
                    {
                        chosen_mj = std::min(kMaxTracks - mj_span, std::max(0, occ.first_open_row));
                        chosen_mn = 0;
                    }
                    else if (dense && use_hint)
                    {
                        occ.dense_row_hint[hint_key] = chosen_mj;
                    }

                    store_item(i, chosen_mj, chosen_mj + mj_span, chosen_mn, chosen_mn + mn_span);
                    if (!dense)
                    {
                        cursor_mj = chosen_mj;
                        cursor_mn = chosen_mn + mn_span;
                        if (cursor_mn >= minor_count)
                        {
                            cursor_mn = 0;
                            cursor_mj = std::min(kMaxTracks - 1, cursor_mj + 1);
                        }
                    }
                }
            }

            if (col_flow)
            {
                col_count = major_count;
                row_count = minor_count;
                explicit_col_start = shift_major;
                explicit_row_start = shift_minor;
            }
            else
            {
                row_count = major_count;
                col_count = minor_count;
                explicit_row_start = shift_major;
                explicit_col_start = shift_minor;
            }
        }

        // ---- Direct absolutely positioned child placement (CSS Grid §9) ----

        float AlignWithinArea(float area_start, float area_size, float margin_a, float margin_b, float border_size, bool auto_a, bool auto_b,
            SelfAlign align)
        {
            const float remaining = area_size - (border_size + margin_a + margin_b);
            if (auto_a || auto_b)
            {
                const int n = (auto_a ? 1 : 0) + (auto_b ? 1 : 0);
                const float space = std::max(0.f, remaining) / static_cast<float>(n);
                return area_start + margin_a + (auto_a ? space : 0.f);
            }
            switch (align)
            {
            case SelfAlign::End: return area_start + margin_a + remaining;
            case SelfAlign::Center: return area_start + margin_a + 0.5f * remaining;
            case SelfAlign::Start:
            case SelfAlign::Baseline:
            case SelfAlign::Stretch:
            case SelfAlign::Normal: return area_start + margin_a;
            }
            return area_start + margin_a;
        }

        void FormatAbsoluteChild(Element* child, Element* element_grid, GridContainer* grid_container_box, const Box& grid_box,
            const std::vector<Track>& col_tracks, const std::vector<Track>& row_tracks, const TemplateAreas& areas,
            int explicit_cols, int explicit_rows, int explicit_col_start, int explicit_row_start)
        {
            const Vector2f pad_pos = grid_box.GetPosition(BoxArea::Padding);
            const Vector2f pad_size = grid_box.GetSize(BoxArea::Padding);
            const Vector2f content_pos = grid_box.GetPosition(BoxArea::Content);
            const Vector2f content_size = grid_box.GetSize();

            GridLineSpec cs, ce, rs, re;
            ParseGridLine(GetStringProp(child, g_ids.column_start), cs);
            ParseGridLine(GetStringProp(child, g_ids.column_end), ce);
            ParseGridLine(GetStringProp(child, g_ids.row_start), rs);
            ParseGridLine(GetStringProp(child, g_ids.row_end), re);

            auto resolve_abs_axis = [&](const GridLineSpec& raw_s, const GridLineSpec& raw_e, int exp_count, int exp_start,
                                        const std::vector<Track>& tracks, float pad_start, float pad_len, float c_start, float c_len, bool is_row,
                                        float& out_start, float& out_end) {
                auto resolve_one = [&](const GridLineSpec& spec, bool is_end, bool& definite, int& line_idx) {
                    definite = false;
                    line_idx = 0;
                    if (spec.kind == GridLineSpec::Kind::Line)
                    {
                        definite = true;
                        const int rel = (spec.number > 0) ? (spec.number - 1) : (exp_count + 1 + spec.number);
                        line_idx = rel + exp_start;
                    }
                    else if (spec.kind == GridLineSpec::Kind::Named)
                    {
                        int rel = 0;
                        if (ResolveNamedAreaLine(areas, spec.name, is_row, is_end, rel))
                        {
                            definite = true;
                            line_idx = rel + exp_start;
                        }
                    }
                };
                bool hs = false, he = false;
                int ls = 0, le = 0;
                resolve_one(raw_s, false, hs, ls);
                resolve_one(raw_e, true, he, le);
                if (hs && he && le < ls)
                    std::swap(ls, le);
                else if (hs && raw_e.kind == GridLineSpec::Kind::Span)
                {
                    he = true;
                    le = ls + raw_e.number;
                }
                else if (he && raw_s.kind == GridLineSpec::Kind::Span)
                {
                    hs = true;
                    ls = le - raw_s.number;
                }

                out_start = hs ? LineCoordinate(tracks, ls, c_start, c_len) : pad_start;
                out_end = he ? LineCoordinate(tracks, le, c_start, c_len) : (pad_start + pad_len);
                if (out_end < out_start)
                    out_end = out_start;
            };

            float area_l = 0.f, area_r = 0.f, area_t = 0.f, area_b = 0.f;
            resolve_abs_axis(cs, ce, explicit_cols, explicit_col_start, col_tracks, pad_pos.x, pad_size.x, content_pos.x, content_size.x, false, area_l, area_r);
            resolve_abs_axis(rs, re, explicit_rows, explicit_row_start, row_tracks, pad_pos.y, pad_size.y, content_pos.y, content_size.y, true, area_t, area_b);

            const Vector2f area_size(std::max(0.f, area_r - area_l), std::max(0.f, area_b - area_t));
            Box child_box;
            LayoutDetails::BuildBox(child_box, area_size, child, Rml::BuildBoxMode::Block);
            FormattingContext::FormatIndependent(grid_container_box, child, &child_box, FormattingContextType::Block);

            const Box& final_box = child->GetBox();
            const ComputedValues& computed = child->GetComputedValues();
            const Vector2f border_size = final_box.GetSize(BoxArea::Border);
            const float ml = final_box.GetEdge(BoxArea::Margin, BoxEdge::Left);
            const float mr = final_box.GetEdge(BoxArea::Margin, BoxEdge::Right);
            const float mt = final_box.GetEdge(BoxArea::Margin, BoxEdge::Top);
            const float mb = final_box.GetEdge(BoxArea::Margin, BoxEdge::Bottom);

            Vector2f offset;
            if (computed.left().type != Style::Left::Auto)
                offset.x = area_l + Rml::ResolveValue(computed.left(), area_size.x) + ml;
            else if (computed.right().type != Style::Right::Auto)
                offset.x = area_r - Rml::ResolveValue(computed.right(), area_size.x) - border_size.x - mr;
            else
                offset.x = AlignWithinArea(area_l, area_size.x, ml, mr, border_size.x, false, false, GetJustifySelf(child, element_grid));

            if (computed.top().type != Style::Top::Auto)
                offset.y = area_t + Rml::ResolveValue(computed.top(), area_size.y) + mt;
            else if (computed.bottom().type != Style::Bottom::Auto)
                offset.y = area_b - Rml::ResolveValue(computed.bottom(), area_size.y) - border_size.y - mb;
            else
                offset.y = AlignWithinArea(area_t, area_size.y, mt, mb, border_size.y, false, false, GetAlignSelf(child, element_grid));

            child->SetOffset(offset, element_grid);
        }

        // ---- Core formatting entry point ----

        struct GridContext
        {
            Element* element_grid = nullptr;
            GridContainer* grid_container_box = nullptr;
            Vector2f available_content_size;
            Vector2f content_containing_block;
            Vector2f content_offset;
            Vector2f min_size;
            Vector2f max_size;
            bool max_content_mode = false;
            bool width_only = false;

            TemplateAreas areas;
            TrackList col_list;
            TrackList row_list;
            std::vector<TrackSize> auto_col_specs;
            std::vector<TrackSize> auto_row_specs;
            AutoFlow flow;

            std::vector<Track> col_tracks;
            std::vector<Track> row_tracks;
            std::vector<Element*> direct_abs_children;
            int explicit_cols = 0;
            int explicit_rows = 0;
            int explicit_col_start = 0;
            int explicit_row_start = 0;

            void FormatGrid(Vector2f& out_content_size, Vector2f& out_visible_overflow, Vector2f& out_scrollable_content, float& out_baseline)
            {
                const ComputedValues& cg = element_grid->GetComputedValues();
                const float col_base = available_content_size.x >= 0.f ? available_content_size.x : 0.f;
                const float row_base = available_content_size.y >= 0.f ? available_content_size.y : 0.f;
                const float col_gap = std::max(0.f, Rml::ResolveValue(cg.column_gap(), col_base));
                const float row_gap = std::max(0.f, Rml::ResolveValue(cg.row_gap(), row_base));

                const ContentAlign justify_content = ReadContentAlign(element_grid, PropertyId::JustifyContent);
                const ContentAlign align_content = ReadContentAlign(element_grid, PropertyId::AlignContent);

                // Read grid container template definitions.
                ParseTemplateAreas(GetStringProp(element_grid, g_ids.template_areas), areas, false);
                ParseTrackList(GetStringProp(element_grid, g_ids.template_columns), col_list, false);
                ParseTrackList(GetStringProp(element_grid, g_ids.template_rows), row_list, false);
                if (!ParseAutoTrackList(GetStringProp(element_grid, g_ids.auto_columns), auto_col_specs))
                    auto_col_specs.clear();
                if (!ParseAutoTrackList(GetStringProp(element_grid, g_ids.auto_rows), auto_row_specs))
                    auto_row_specs.clear();
                if (!ParseAutoFlow(GetStringProp(element_grid, g_ids.auto_flow), flow))
                    flow = {};

                // Expand explicit track definitions.
                std::vector<TrackSize> exp_col_specs = ExpandTrackList(element_grid, col_list, max_content_mode ? -1.f : available_content_size.x, col_gap);
                std::vector<TrackSize> exp_row_specs = ExpandTrackList(element_grid, row_list, max_content_mode ? -1.f : available_content_size.y, row_gap);

                explicit_cols = std::clamp(std::max(static_cast<int>(exp_col_specs.size()), areas.cols), 0, kMaxTracks);
                explicit_rows = std::clamp(std::max(static_cast<int>(exp_row_specs.size()), areas.rows), 0, kMaxTracks);

                // Collect in-flow grid items and handle out-of-flow children.
                const int num_children = element_grid->GetNumChildren();
                const bool is_abs_cb = grid_container_box->IsAbsolutePositioningContainingBlock();
                std::vector<GridItem> items;
                direct_abs_children.clear();
                items.reserve(static_cast<size_t>(std::min(num_children, kMaxItemsPerGrid)));

                for (int i = 0; i < num_children; ++i)
                {
                    Element* child = element_grid->GetChild(i);
                    const ComputedValues& cc = child->GetComputedValues();
                    if (cc.display() == Style::Display::None)
                        continue;
                    // A blank between two items is not an item.
                    if (auto* text = rmlui_dynamic_cast<Rml::ElementText*>(child); text != nullptr && text->GetText().find_first_not_of(" \t\r\n\f") == std::string::npos)
                    {
                        text->ClearLines();
                        continue;
                    }
                    if (cc.position() == Style::Position::Absolute || cc.position() == Style::Position::Fixed)
                    {
                        if (is_abs_cb)
                        {
                            direct_abs_children.push_back(child);
                        }
                        else
                        {
                            ContainerBox* abs_cb = LayoutDetails::GetContainingBlock(grid_container_box, cc.position()).container;
                            abs_cb->AddAbsoluteElement(child, Vector2f(0.f), element_grid);
                        }
                        continue;
                    }
                    if (cc.position() == Style::Position::Relative)
                        grid_container_box->AddRelativeElement(child);

                    if (static_cast<int>(items.size()) >= kMaxItemsPerGrid)
                        continue;

                    GridItem item;
                    item.element = child;
                    LayoutDetails::BuildBox(item.box, content_containing_block, child, Rml::BuildBoxMode::UnalignedBlock);
                    ParseGridLine(GetStringProp(child, g_ids.column_start), item.raw_col_start);
                    ParseGridLine(GetStringProp(child, g_ids.column_end), item.raw_col_end);
                    ParseGridLine(GetStringProp(child, g_ids.row_start), item.raw_row_start);
                    ParseGridLine(GetStringProp(child, g_ids.row_end), item.raw_row_end);
                    item.align_self = GetAlignSelf(child, element_grid);
                    item.justify_self = GetJustifySelf(child, element_grid);
                    items.push_back(std::move(item));
                }

                // Auto-place all items.
                int col_count = std::max(1, explicit_cols);
                int row_count = std::max(1, explicit_rows);
                explicit_col_start = 0;
                explicit_row_start = 0;
                if (!items.empty())
                {
                    PlaceItems(items, areas, flow, col_count, row_count, explicit_col_start, explicit_row_start, explicit_cols, explicit_rows);
                }
                else
                {
                    col_count = explicit_cols;
                    row_count = explicit_rows;
                }

                // Build column and row track vectors.
                auto build_tracks = [&](int count, int exp_start, int exp_count, const std::vector<TrackSize>& exp_specs,
                                        const std::vector<TrackSize>& auto_specs) {
                    std::vector<Track> out(static_cast<size_t>(std::clamp(count, 0, kMaxTracks)));
                    for (int t = 0; t < static_cast<int>(out.size()); ++t)
                    {
                        const int rel = t - exp_start;
                        if (rel >= 0 && rel < static_cast<int>(exp_specs.size()))
                            out[static_cast<size_t>(t)].spec = exp_specs[static_cast<size_t>(rel)];
                        else
                            out[static_cast<size_t>(t)].spec = GetImplicitTrackSpec(auto_specs, t, exp_start, exp_count);
                    }
                    return out;
                };

                col_tracks = build_tracks(col_count, explicit_col_start, explicit_cols, exp_col_specs, auto_col_specs);
                row_tracks = build_tracks(row_count, explicit_row_start, explicit_rows, exp_row_specs, auto_row_specs);

                // Collapse empty auto-fit tracks (§7.2.2.2).
                if (col_list.repeat_mode == TrackList::RepeatMode::AutoFit && !col_tracks.empty())
                {
                    std::vector<uint8_t> used(col_tracks.size(), 0);
                    int remaining = static_cast<int>(used.size());
                    for (const GridItem& it : items)
                    {
                        if (remaining == 0)
                            break;
                        for (int c = it.col_start; c < it.col_end && c < static_cast<int>(used.size()); ++c)
                        {
                            if (!used[static_cast<size_t>(c)])
                            {
                                used[static_cast<size_t>(c)] = 1;
                                --remaining;
                            }
                        }
                    }
                    for (size_t c = 0; c < col_tracks.size(); ++c)
                        if (col_tracks[c].spec.is_auto_repeat_member && !used[c])
                            col_tracks[c].collapsed = true;
                }
                if (row_list.repeat_mode == TrackList::RepeatMode::AutoFit && !row_tracks.empty())
                {
                    std::vector<uint8_t> used(row_tracks.size(), 0);
                    int remaining = static_cast<int>(used.size());
                    for (const GridItem& it : items)
                    {
                        if (remaining == 0)
                            break;
                        for (int r = it.row_start; r < it.row_end && r < static_cast<int>(used.size()); ++r)
                        {
                            if (!used[static_cast<size_t>(r)])
                            {
                                used[static_cast<size_t>(r)] = 1;
                                --remaining;
                            }
                        }
                    }
                    for (size_t r = 0; r < row_tracks.size(); ++r)
                        if (row_tracks[r].spec.is_auto_repeat_member && !used[r])
                            row_tracks[r].collapsed = true;
                }

                // Size column tracks and compute their offsets.
                const float col_avail = max_content_mode ? -1.f : available_content_size.x;
                SizeTracks(element_grid, col_tracks, items, true, col_avail, col_gap, justify_content, grid_container_box,
                    content_containing_block.x, content_containing_block.y, available_content_size.y >= 0.f, max_content_mode);
                const float used_width = LayoutTrackOffsets(col_tracks, col_avail, col_gap, justify_content);
                const float final_content_w = available_content_size.x >= 0.f && !max_content_mode && !width_only
                    ? available_content_size.x
                    : std::clamp(used_width, min_size.x, max_size.x);

                if (width_only)
                {
                    out_content_size = Vector2f(final_content_w, 0.f);
                    return;
                }

                // Compute each item's horizontal grid area and edges so row sizing can wrap items at their real widths
                // and the final pass can reuse the cached LayoutBox without formatting items twice.
                for (GridItem& it : items)
                {
                    GetAreaSpan(col_tracks, it.col_start, it.col_end, final_content_w, it.area_x, it.area_w);
                    const ComputedValues& cc = it.element->GetComputedValues();
                    ComputeItemEdges(cc, it.area_w, it.margin_l, it.margin_r, it.margin_t, it.margin_b, it.h_pb, it.v_pb,
                        it.auto_margin_l, it.auto_margin_r, it.auto_margin_t, it.auto_margin_b);
                    const float cb_w = std::max(0.f, it.area_w);
                    it.box.SetEdge(BoxArea::Padding, BoxEdge::Left, std::max(0.f, Rml::ResolveValue(cc.padding_left(), cb_w)));
                    it.box.SetEdge(BoxArea::Padding, BoxEdge::Right, std::max(0.f, Rml::ResolveValue(cc.padding_right(), cb_w)));
                    it.box.SetEdge(BoxArea::Padding, BoxEdge::Top, std::max(0.f, Rml::ResolveValue(cc.padding_top(), cb_w)));
                    it.box.SetEdge(BoxArea::Padding, BoxEdge::Bottom, std::max(0.f, Rml::ResolveValue(cc.padding_bottom(), cb_w)));
                    it.box.SetEdge(BoxArea::Margin, BoxEdge::Left, it.margin_l);
                    it.box.SetEdge(BoxArea::Margin, BoxEdge::Right, it.margin_r);
                    it.box.SetEdge(BoxArea::Margin, BoxEdge::Top, it.margin_t);
                    it.box.SetEdge(BoxArea::Margin, BoxEdge::Bottom, it.margin_b);
                }

                // Size row tracks and compute their offsets.
                const float row_avail = max_content_mode ? -1.f : available_content_size.y;
                SizeTracks(element_grid, row_tracks, items, false, row_avail, row_gap, align_content, grid_container_box,
                    content_containing_block.x, content_containing_block.y, available_content_size.y >= 0.f, max_content_mode);
                float used_height = LayoutTrackOffsets(row_tracks, row_avail, row_gap, align_content);
                float final_content_h = available_content_size.y >= 0.f && !max_content_mode
                    ? available_content_size.y
                    : std::clamp(used_height, min_size.y, max_size.y);

                // If auto height was raised by min-height, stretch/align rows to the clamped height.
                if (available_content_size.y < 0.f && !max_content_mode && final_content_h > used_height)
                {
                    if (align_content == ContentAlign::Stretch || align_content == ContentAlign::Normal)
                    {
                        int auto_rows = 0;
                        for (const Track& tr : row_tracks)
                            if (!tr.collapsed && tr.spec.IsAutoMax())
                                ++auto_rows;
                        if (auto_rows > 0)
                        {
                            const float add = (final_content_h - used_height) / static_cast<float>(auto_rows);
                            for (Track& tr : row_tracks)
                                if (!tr.collapsed && tr.spec.IsAutoMax())
                                    tr.final_size += add;
                        }
                    }
                    LayoutTrackOffsets(row_tracks, final_content_h, row_gap, align_content);
                }

                out_content_size = Vector2f(final_content_w, final_content_h);

                if (max_content_mode)
                    return;

                // Determine final sizes and format all in-flow items.
                for (GridItem& it : items)
                {
                    GetAreaSpan(row_tracks, it.row_start, it.row_end, final_content_h, it.area_y, it.area_h);

                    const ComputedValues& cc = it.element->GetComputedValues();
                    const bool stretch_x = ShouldStretch(it.justify_self, it.element) && !it.auto_margin_l && !it.auto_margin_r;
                    const bool stretch_y = ShouldStretch(it.align_self, it.element) && !it.auto_margin_t && !it.auto_margin_b;

                    // Horizontal content size.
                    const float min_w = AdjustForBoxSizing(Rml::ResolveValueOr(cc.min_width(), it.area_w, 0.f), it.h_pb, cc.box_sizing());
                    const float max_w = AdjustForBoxSizing(Rml::ResolveValueOr(cc.max_width(), it.area_w, FLT_MAX), it.h_pb, cc.box_sizing());
                    const float eff_max_w = std::max(min_w, max_w);
                    const float h_edges = it.h_pb + it.margin_l + it.margin_r;

                    float inner_w = 0.f;
                    if (cc.width().type == Style::LengthPercentageAuto::Length)
                        inner_w = std::clamp(AdjustForBoxSizing(cc.width().value, it.h_pb, cc.box_sizing()), min_w, eff_max_w);
                    else if (cc.width().type == Style::LengthPercentageAuto::Percentage)
                        inner_w = std::clamp(AdjustForBoxSizing(cc.width().value * 0.01f * it.area_w, it.h_pb, cc.box_sizing()), min_w, eff_max_w);
                    else if (stretch_x)
                        inner_w = std::clamp(std::max(0.f, it.area_w - h_edges), min_w, eff_max_w);
                    else
                    {
                        const float min_c = std::max(0.f, GetItemMinContentW(it, it.area_w, it.area_h) - h_edges);
                        const float max_c = std::max(0.f, GetItemMaxContentW(it, it.area_w, it.area_h) - h_edges);
                        const float fit = std::min(std::max(min_c, std::max(0.f, it.area_w - h_edges)), max_c);
                        inner_w = std::clamp(fit, min_w, eff_max_w);
                    }

                    // Vertical content size.
                    const bool definite_area_h = (available_content_size.y >= 0.f || it.area_h > 0.f);
                    const float min_h = (cc.min_height().type == Style::LengthPercentage::Percentage && !definite_area_h)
                        ? 0.f
                        : AdjustForBoxSizing(Rml::ResolveValueOr(cc.min_height(), it.area_h, 0.f), it.v_pb, cc.box_sizing());
                    const float max_h = (cc.max_height().type == Style::LengthPercentage::Percentage && !definite_area_h)
                        ? FLT_MAX
                        : AdjustForBoxSizing(Rml::ResolveValueOr(cc.max_height(), it.area_h, FLT_MAX), it.v_pb, cc.box_sizing());
                    const float eff_max_h = std::max(min_h, max_h);
                    const float v_edges = it.v_pb + it.margin_t + it.margin_b;

                    float inner_h = 0.f;
                    if (cc.height().type == Style::LengthPercentageAuto::Length)
                        inner_h = std::clamp(AdjustForBoxSizing(cc.height().value, it.v_pb, cc.box_sizing()), min_h, eff_max_h);
                    else if (cc.height().type == Style::LengthPercentageAuto::Percentage && definite_area_h)
                        inner_h = std::clamp(AdjustForBoxSizing(cc.height().value * 0.01f * it.area_h, it.v_pb, cc.box_sizing()), min_h, eff_max_h);
                    else if (stretch_y)
                        inner_h = std::clamp(std::max(0.f, it.area_h - v_edges), min_h, eff_max_h);
                    else
                    {
                        const float outer_h = MeasureItemOuterHeight(it, grid_container_box, inner_w, it.area_w, it.area_h, definite_area_h);
                        inner_h = std::clamp(std::max(0.f, outer_h - v_edges), min_h, eff_max_h);
                    }

                    it.used_w = inner_w;
                    it.used_h = inner_h;

                    // Update item box edges resolved against its grid area width.
                    const float cb_w = std::max(0.f, it.area_w);
                    it.box.SetEdge(BoxArea::Padding, BoxEdge::Left, std::max(0.f, Rml::ResolveValue(cc.padding_left(), cb_w)));
                    it.box.SetEdge(BoxArea::Padding, BoxEdge::Right, std::max(0.f, Rml::ResolveValue(cc.padding_right(), cb_w)));
                    it.box.SetEdge(BoxArea::Padding, BoxEdge::Top, std::max(0.f, Rml::ResolveValue(cc.padding_top(), cb_w)));
                    it.box.SetEdge(BoxArea::Padding, BoxEdge::Bottom, std::max(0.f, Rml::ResolveValue(cc.padding_bottom(), cb_w)));
                    it.box.SetEdge(BoxArea::Margin, BoxEdge::Left, it.margin_l);
                    it.box.SetEdge(BoxArea::Margin, BoxEdge::Right, it.margin_r);
                    it.box.SetEdge(BoxArea::Margin, BoxEdge::Top, it.margin_t);
                    it.box.SetEdge(BoxArea::Margin, BoxEdge::Bottom, it.margin_b);
                    it.box.SetContent(Vector2f(inner_w, inner_h));

                    const float border_w = inner_w + it.h_pb;
                    const float border_h = inner_h + it.v_pb;
                    it.offset_x = AlignWithinArea(it.area_x, it.area_w, it.margin_l, it.margin_r, border_w, it.auto_margin_l, it.auto_margin_r,
                        it.justify_self);
                    it.offset_y = AlignWithinArea(it.area_y, it.area_h, it.margin_t, it.margin_b, border_h, it.auto_margin_t, it.auto_margin_b,
                        it.align_self);

                    if (it.align_self == SelfAlign::Baseline && !it.auto_margin_t && !it.auto_margin_b)
                    {
                        const float top_edge = it.box.GetEdge(BoxArea::Margin, BoxEdge::Top) + it.box.GetEdge(BoxArea::Border, BoxEdge::Top) +
                            it.box.GetEdge(BoxArea::Padding, BoxEdge::Top);
                        it.baseline_top = top_edge + 0.5f * it.element->GetLineHeight();
                    }
                }

                // Resolve baseline alignment per starting row.
                std::unordered_map<int, float> row_max_baseline;
                for (const GridItem& it : items)
                {
                    if (it.baseline_top > -FLT_MAX * 0.5f)
                    {
                        float& best = row_max_baseline[it.row_start];
                        best = std::max(best, it.baseline_top);
                    }
                }
                for (GridItem& it : items)
                {
                    if (it.baseline_top > -FLT_MAX * 0.5f)
                    {
                        const float max_b = row_max_baseline[it.row_start];
                        it.offset_y = it.area_y + max_b - it.baseline_top + it.margin_t;
                    }
                }

                // Format items (reusing cached auto-height LayoutBox when dimensions match) and propagate overflow & baseline.
                bool baseline_set = false;
                for (GridItem& it : items)
                {
                    const bool can_reuse = it.cached_height_valid && it.cached_height_lb &&
                        std::abs(it.cached_height_inner_w - it.used_w) <= 0.01f &&
                        std::abs(it.cached_height_inner_h - it.used_h) <= 0.01f;
                    UniquePtr<LayoutBox> item_lb = can_reuse
                        ? std::move(it.cached_height_lb)
                        : FormattingContext::FormatIndependent(grid_container_box, it.element, &it.box, FormattingContextType::Block);
                    const Vector2f item_offset(it.offset_x, it.offset_y);
                    it.element->SetOffset(content_offset + item_offset, element_grid);

                    if (!baseline_set && item_lb && item_lb->GetBaselineOfLastLine(out_baseline))
                    {
                        out_baseline += content_offset.y + item_offset.y;
                        baseline_set = true;
                    }

                    if (item_lb)
                    {
                        const Vector2f overflow_size = item_offset + item_lb->GetVisibleOverflowSize();
                        out_visible_overflow = Rml::Math::Max(out_visible_overflow, overflow_size);
                    }

                    const Vector2f margin_br(it.box.GetEdge(BoxArea::Margin, BoxEdge::Right), it.box.GetEdge(BoxArea::Margin, BoxEdge::Bottom));
                    const Vector2f scrollable_item = item_offset + it.box.GetSize(BoxArea::Border) + margin_br;
                    out_scrollable_content = Rml::Math::Max(out_scrollable_content, scrollable_item);
                }
            }
        };
        float GetIntrinsicWidth(Element* element, bool is_min_content)
        {
            ScopedFormatDepth depth_guard;
            if (!depth_guard.allowed)
                return 0.f;
            ScopedMeasureCache cache_guard;

            const Vector2f infinity(10000.f, 10000.f);
            RootBox root(infinity);
            auto grid_container_box = Rml::MakeUnique<GridContainer>(element, &root);

            auto ctx = Rml::MakeUnique<GridContext>();
            ctx->element_grid = element;
            ctx->grid_container_box = grid_container_box.get();
            ctx->available_content_size = Vector2f(is_min_content ? 0.f : -1.f, -1.f);
            ctx->content_containing_block = is_min_content ? Vector2f(0.f, 10000.f) : infinity;
            ctx->max_size = Vector2f(FLT_MAX, FLT_MAX);
            ctx->max_content_mode = !is_min_content;
            ctx->width_only = true;

            Vector2f content_size, visible_overflow, scrollable_content;
            float baseline = 0.f;
            ctx->FormatGrid(content_size, visible_overflow, scrollable_content, baseline);
            return content_size.x;
        }
    }

    void RegisterProperties()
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

        auto add = [](const char* name, const char* initial, const char* parser) {
            return StyleSheetSpecification::RegisterProperty(name, initial, false, true).AddParser(parser).GetId();
        };

        g_ids.template_columns = add("grid-template-columns", "none", "weft_grid_tracks");
        g_ids.template_rows = add("grid-template-rows", "none", "weft_grid_tracks");
        g_ids.template_areas = add("grid-template-areas", "none", "weft_grid_areas");
        g_ids.auto_columns = add("grid-auto-columns", "auto", "weft_grid_auto_tracks");
        g_ids.auto_rows = add("grid-auto-rows", "auto", "weft_grid_auto_tracks");
        g_ids.auto_flow = add("grid-auto-flow", "row", "weft_grid_auto_flow");
        g_ids.column_start = add("grid-column-start", "auto", "weft_grid_line");
        g_ids.column_end = add("grid-column-end", "auto", "weft_grid_line");
        g_ids.row_start = add("grid-row-start", "auto", "weft_grid_line");
        g_ids.row_end = add("grid-row-end", "auto", "weft_grid_line");

        g_ids.justify_items = StyleSheetSpecification::RegisterProperty("justify-items", "normal", false, true)
                                  .AddParser("keyword", "flex-start=0, flex-end=1, center=2, baseline=3, stretch=4, start=0, end=1, self-start=0, self-end=1, left=0, right=1, normal=5")
                                  .GetId();
        g_ids.justify_self = StyleSheetSpecification::RegisterProperty("justify-self", "auto", false, true)
                                 .AddParser("keyword", "auto=0, flex-start=1, flex-end=2, center=3, baseline=4, stretch=5, start=1, end=2, self-start=1, self-end=2, left=1, right=2, normal=6")
                                 .GetId();

        g_ids.sh_grid_column = StyleSheetSpecification::RegisterShorthand("grid-column", "grid-column-start, grid-column-end", ShorthandType::FallThrough);
        g_ids.sh_grid_row = StyleSheetSpecification::RegisterShorthand("grid-row", "grid-row-start, grid-row-end", ShorthandType::FallThrough);
        g_ids.sh_grid_area = StyleSheetSpecification::RegisterShorthand("grid-area", "grid-row-start, grid-column-start, grid-row-end, grid-column-end", ShorthandType::FallThrough);
        g_ids.sh_place_content = StyleSheetSpecification::RegisterShorthand("place-content", "align-content, justify-content", ShorthandType::Replicate);
        g_ids.sh_place_items = StyleSheetSpecification::RegisterShorthand("place-items", "align-items, justify-items", ShorthandType::Replicate);
        g_ids.sh_place_self = StyleSheetSpecification::RegisterShorthand("place-self", "align-self, justify-self", ShorthandType::Replicate);
    }

    int DeclareProperty(const PropertySpecification& /*specification*/, PropertyDictionary& dictionary, const std::string& name, const std::string& value)
    {
        if (value.find("var(") != std::string::npos)
            return -1;

        auto set_text = [&](PropertyId id, std::string text) {
            dictionary.SetProperty(id, Property(String(std::move(text)), Unit::STRING));
        };

        if (name == "grid-template-columns" || name == "grid-template-rows")
        {
            std::string prepared;
            if (!weft::css::Prepare(value, prepared))
                return 0;
            TrackList list;
            if (!ParseTrackList(prepared, list, true))
                return 0;
            set_text(name == "grid-template-columns" ? g_ids.template_columns : g_ids.template_rows, std::move(prepared));
            return 1;
        }
        if (name == "grid-auto-columns" || name == "grid-auto-rows")
        {
            std::string prepared;
            if (!weft::css::Prepare(value, prepared))
                return 0;
            std::vector<TrackSize> list;
            if (!ParseAutoTrackList(prepared, list))
                return 0;
            set_text(name == "grid-auto-columns" ? g_ids.auto_columns : g_ids.auto_rows, std::move(prepared));
            return 1;
        }
        if (name == "grid-template-areas")
        {
            TemplateAreas areas;
            if (!ParseTemplateAreas(value, areas, true))
                return 0;
            set_text(g_ids.template_areas, value);
            return 1;
        }
        if (name == "grid-auto-flow")
        {
            AutoFlow flow;
            if (!ParseAutoFlow(value, flow))
                return 0;
            set_text(g_ids.auto_flow, value);
            return 1;
        }
        if (name == "grid-column-start" || name == "grid-column-end" || name == "grid-row-start" || name == "grid-row-end")
        {
            GridLineSpec line;
            if (!ParseGridLine(value, line))
                return 0;
            const PropertyId id = (name == "grid-column-start") ? g_ids.column_start
                : (name == "grid-column-end")                   ? g_ids.column_end
                : (name == "grid-row-start")                    ? g_ids.row_start
                                                                : g_ids.row_end;
            set_text(id, value);
            return 1;
        }
        return -1;
    }

    int DeclareShorthand(const PropertySpecification& /*specification*/, PropertyDictionary& dictionary, ShorthandId id, const std::string& value)
    {
        auto set_line = [&](PropertyId pid, std::string_view text) {
            dictionary.SetProperty(pid, Property(String(Trim(text)), Unit::STRING));
        };

        if (id == g_ids.sh_grid_column || id == g_ids.sh_grid_row)
        {
            const std::vector<std::string_view> parts = SplitTopLevel(value, '/');
            if (parts.empty() || parts.size() > 2)
                return 0;
            GridLineSpec start, end;
            if (!ParseGridLine(parts[0], start))
                return 0;
            std::string_view end_text = "auto";
            if (parts.size() == 2)
            {
                if (!ParseGridLine(parts[1], end))
                    return 0;
                end_text = parts[1];
            }
            else if (start.kind == GridLineSpec::Kind::Named)
            {
                end_text = parts[0];
            }
            const bool is_col = (id == g_ids.sh_grid_column);
            set_line(is_col ? g_ids.column_start : g_ids.row_start, parts[0]);
            set_line(is_col ? g_ids.column_end : g_ids.row_end, end_text);
            return 1;
        }

        if (id == g_ids.sh_grid_area)
        {
            const std::vector<std::string_view> parts = SplitTopLevel(value, '/');
            if (parts.empty() || parts.size() > 4)
                return 0;
            GridLineSpec specs[4];
            for (size_t i = 0; i < parts.size(); ++i)
                if (!ParseGridLine(parts[i], specs[i]))
                    return 0;

            const std::string_view rs_text = parts[0];
            const std::string_view cs_text = (parts.size() >= 2) ? parts[1] : (specs[0].kind == GridLineSpec::Kind::Named ? parts[0] : "auto");
            const std::string_view re_text = (parts.size() >= 3) ? parts[2] : (specs[0].kind == GridLineSpec::Kind::Named ? parts[0] : "auto");
            const GridLineSpec& cs_spec = (parts.size() >= 2) ? specs[1] : specs[0];
            const std::string_view ce_text = (parts.size() >= 4) ? parts[3] : (cs_spec.kind == GridLineSpec::Kind::Named ? cs_text : "auto");

            set_line(g_ids.row_start, rs_text);
            set_line(g_ids.column_start, cs_text);
            set_line(g_ids.row_end, re_text);
            set_line(g_ids.column_end, ce_text);
            return 1;
        }

        return -1;
    }

    UniquePtr<LayoutBox> Format(ContainerBox* parent_container, Element* element, const Box* override_initial_box)
    {
        auto grid_container_box = Rml::MakeUnique<GridContainer>(element, parent_container);
        ScopedFormatDepth depth_guard;
        if (!depth_guard.allowed)
        {
            grid_container_box->Close(Vector2f(0.f), Vector2f(0.f), Box(), 0.f);
            return grid_container_box;
        }
        ScopedMeasureCache cache_guard;

        ElementScroll* element_scroll = element->GetElementScroll();
        const ComputedValues& computed = element->GetComputedValues();

        const Vector2f containing_block = LayoutDetails::GetContainingBlock(parent_container, element->GetPosition()).size;
        Box& box = grid_container_box->GetBox();
        if (override_initial_box)
            box = *override_initial_box;
        else
            LayoutDetails::BuildBox(box, containing_block, element, Rml::BuildBoxMode::Block);

        grid_container_box->ResetScrollbars(box);

        auto ctx = Rml::MakeUnique<GridContext>();
        ctx->element_grid = element;
        ctx->grid_container_box = grid_container_box.get();
        LayoutDetails::GetMinMaxWidth(ctx->min_size.x, ctx->max_size.x, computed, box, containing_block.x);
        LayoutDetails::GetMinMaxHeight(ctx->min_size.y, ctx->max_size.y, computed, box, containing_block.y);
        ctx->max_size = Rml::Math::Max(ctx->min_size, ctx->max_size);

        const Vector2f box_content_size = box.GetSize();
        const bool auto_height = (box_content_size.y < 0.f);
        ctx->content_offset = box.GetPosition();

        for (int iter = 0; iter < 3; ++iter)
        {
            const Vector2f scrollbar_size(
                element_scroll->GetScrollbarSize(ElementScroll::VERTICAL),
                element_scroll->GetScrollbarSize(ElementScroll::HORIZONTAL));

            ctx->available_content_size = Rml::Math::Max(box_content_size - scrollbar_size, Vector2f(0.f));
            ctx->content_containing_block = ctx->available_content_size;
            if (auto_height)
            {
                ctx->available_content_size.y = -1.f;
                ctx->content_containing_block.y = containing_block.y;
            }

            Vector2f content_size, visible_overflow, scrollable_content;
            float baseline = 0.f;
            ctx->FormatGrid(content_size, visible_overflow, scrollable_content, baseline);

            if (auto_height && !grid_container_box->CatchOverflow(visible_overflow, scrollable_content, box, ctx->max_size.y))
                continue;

            Vector2f formatted_content_size = box_content_size;
            if (auto_height)
                formatted_content_size.y = content_size.y + scrollbar_size.y;

            Box sized_box = box;
            sized_box.SetContent(formatted_content_size);

            if (grid_container_box->CatchOverflow(visible_overflow, scrollable_content, sized_box, -1.f))
            {
                // Format direct absolutely positioned children against their resolved grid areas.
                for (Element* abs_child : ctx->direct_abs_children)
                {
                    FormatAbsoluteChild(abs_child, element, grid_container_box.get(), sized_box, ctx->col_tracks, ctx->row_tracks, ctx->areas,
                        ctx->explicit_cols, ctx->explicit_rows, ctx->explicit_col_start, ctx->explicit_row_start);
                }

                const float element_baseline =
                    sized_box.GetSizeAcross(BoxDirection::Vertical, BoxArea::Border) + sized_box.GetEdge(BoxArea::Margin, BoxEdge::Bottom) - baseline;
                if (grid_container_box->Close(visible_overflow, scrollable_content, sized_box, element_baseline))
                    break;
            }
        }

        return grid_container_box;
    }

    Vector2f GetMaxContentSize(Element* element)
    {
        ScopedFormatDepth depth_guard;
        if (!depth_guard.allowed)
            return Vector2f(0.f, 0.f);
        ScopedMeasureCache cache_guard;

        const Vector2f infinity(10000.f, 10000.f);
        RootBox root(infinity);
        auto grid_container_box = Rml::MakeUnique<GridContainer>(element, &root);

        auto ctx = Rml::MakeUnique<GridContext>();
        ctx->element_grid = element;
        ctx->grid_container_box = grid_container_box.get();
        ctx->available_content_size = Vector2f(-1.f, -1.f);
        ctx->content_containing_block = infinity;
        ctx->max_size = Vector2f(FLT_MAX, FLT_MAX);
        ctx->max_content_mode = true;

        Vector2f content_size, visible_overflow, scrollable_content;
        float baseline = 0.f;
        ctx->FormatGrid(content_size, visible_overflow, scrollable_content, baseline);
        return content_size;
    }
}
