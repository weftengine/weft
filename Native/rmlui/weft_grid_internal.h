#pragma once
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
    namespace detail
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

        extern thread_local int g_format_depth;
        extern thread_local int g_measure_depth;
        extern thread_local MeasureCache* g_measure_cache;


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

        extern GridIds g_ids;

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

        struct GridLineSpec
        {
            enum class Kind : uint8_t { Auto, Line, Span, Named };

            Kind kind = Kind::Auto;
            int number = 0;
            std::string name;
        };

        struct AutoFlow
        {
            bool column = false;
            bool dense = false;
        };

        // ---- Alignment helpers ----

        enum class SelfAlign : uint8_t { Start = 0, End = 1, Center = 2, Baseline = 3, Stretch = 4, Normal = 5 };
        enum class ContentAlign : uint8_t { Start = 0, End = 1, Center = 2, SpaceBetween = 3, SpaceAround = 4, SpaceEvenly = 5, Stretch = 6, Normal = 7 };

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


        // weft_grid_parse.cpp
        bool IsSpace(char c);
        std::string Lowered(std::string_view text);
        std::string_view Trim(std::string_view text);
        bool EndsWith(std::string_view text, std::string_view suffix);
        std::vector<std::string_view> SplitTopLevel(std::string_view text, char sep);
        int CountTrailingZeros64(uint64_t x);
        int CountBits64(uint64_t x);
        bool ParseAutoTrackList(std::string_view text, std::vector<TrackSize>& out);
        bool ParseTrackList(std::string_view text, TrackList& out, bool emit_warnings);
        bool ParseTemplateAreas(std::string_view text, TemplateAreas& out, bool emit_warnings);
        bool ParseGridLine(std::string_view text, GridLineSpec& out);
        bool ParseAutoFlow(std::string_view text, AutoFlow& out);
        void EnsureParser(const char* name, PropertyParser* parser);
        void RegisterGridParsers();
        std::string GetStringProp(Element* element, PropertyId id);

        // weft_grid_place.cpp
        SelfAlign GetAlignSelf(Element* item, Element* container);
        SelfAlign GetJustifySelf(Element* item, Element* container);
        ContentAlign ReadContentAlign(Element* container, PropertyId id);
        bool ShouldStretch(SelfAlign align, Element* item);
        float ResolveBreadth(Element* container, const TrackBreadth& b, float available_size);
        std::vector<TrackSize> ExpandTrackList(Element* container, const TrackList& list, float available_size, float gap);
        TrackSize GetImplicitTrackSpec(const std::vector<TrackSize>& auto_specs, int track_index, int explicit_start, int explicit_count);
        bool ResolveNamedAreaLine(const TemplateAreas& areas, const std::string& name, bool is_row, bool is_end, int& out_line);
        void PlaceItems(std::vector<GridItem>& items, const TemplateAreas& areas, const AutoFlow& flow, int& col_count, int& row_count,
            int& explicit_col_start, int& explicit_row_start, int explicit_cols, int explicit_rows);
        float AlignWithinArea(float area_start, float area_size, float margin_a, float margin_b, float border_size, bool auto_a, bool auto_b, SelfAlign align);
        void FormatAbsoluteChild(Element* child, Element* element_grid, GridContainer* grid_container_box, const Box& grid_box,
            const std::vector<Track>& col_tracks, const std::vector<Track>& row_tracks, const TemplateAreas& areas,
            int explicit_cols, int explicit_rows, int explicit_col_start, int explicit_row_start);

        // weft_grid_tracks.cpp
        void ComputeItemEdges(const ComputedValues& computed, float area_w, float& margin_l, float& margin_r, float& margin_t, float& margin_b,
            float& h_pb, float& v_pb, bool& auto_ml, bool& auto_mr, bool& auto_mt, bool& auto_mb);
        float AdjustForBoxSizing(float size, float pb, Style::BoxSizing sizing);
        float GetIntrinsicWidth(Element* element, bool is_min_content);
        float GetItemMinContentW(GridItem& item, float cb_w, float cb_h);
        float GetItemMaxContentW(GridItem& item, float cb_w, float cb_h);
        float MeasureItemOuterHeight(GridItem& item, ContainerBox* grid_container_box, float inner_w, float cb_w, float cb_h, bool definite_cb_h);
        void SizeTracks(Element* container, std::vector<Track>& tracks, std::vector<GridItem>& items, bool is_column, float available_size, float gap,
            ContentAlign content_align, ContainerBox* grid_container_box, float cb_w, float cb_h, bool definite_h, bool max_content_mode);
        float LayoutTrackOffsets(std::vector<Track>& tracks, float available_size, float gap, ContentAlign align);
        void GetAreaSpan(const std::vector<Track>& tracks, int start, int end, float fallback_size, float& out_pos, float& out_size);
        float LineCoordinate(const std::vector<Track>& tracks, int line_index, float content_offset, float content_size);
    } // namespace detail
} // namespace weft::grid
