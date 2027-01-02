#include "weft_grid_internal.h"

namespace weft::grid
{
    namespace detail
    {
        GridIds g_ids;
        thread_local int g_format_depth = 0;
        thread_local int g_measure_depth = 0;
        thread_local MeasureCache* g_measure_cache = nullptr;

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
            bool container_parsed = false;

            void ParseContainerProperties()
            {
                if (container_parsed)
                    return;
                container_parsed = true;
                ParseTemplateAreas(GetStringProp(element_grid, g_ids.template_areas), areas, false);
                ParseTrackList(GetStringProp(element_grid, g_ids.template_columns), col_list, false);
                ParseTrackList(GetStringProp(element_grid, g_ids.template_rows), row_list, false);
                if (!ParseAutoTrackList(GetStringProp(element_grid, g_ids.auto_columns), auto_col_specs))
                    auto_col_specs.clear();
                if (!ParseAutoTrackList(GetStringProp(element_grid, g_ids.auto_rows), auto_row_specs))
                    auto_row_specs.clear();
                if (!ParseAutoFlow(GetStringProp(element_grid, g_ids.auto_flow), flow))
                    flow = {};
            }

            void FormatGrid(Vector2f& out_content_size, Vector2f& out_visible_overflow, Vector2f& out_scrollable_content, float& out_baseline)
            {
                const ComputedValues& cg = element_grid->GetComputedValues();
                const float col_base = available_content_size.x >= 0.f ? available_content_size.x : 0.f;
                const float row_base = available_content_size.y >= 0.f ? available_content_size.y : 0.f;
                const float col_gap = std::max(0.f, Rml::ResolveValue(cg.column_gap(), col_base));
                const float row_gap = std::max(0.f, Rml::ResolveValue(cg.row_gap(), row_base));

                const ContentAlign justify_content = ReadContentAlign(element_grid, PropertyId::JustifyContent);
                const ContentAlign align_content = ReadContentAlign(element_grid, PropertyId::AlignContent);

                // Parse grid container template definitions once across scrollbar iterations.
                ParseContainerProperties();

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
                    else if (cc.width().type == Style::LengthPercentageAuto::Calc)
                        inner_w = std::clamp(AdjustForBoxSizing(Rml::ResolveValueOr(cc.width(), it.area_w, 0.f), it.h_pb, cc.box_sizing()), min_w, eff_max_w);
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
                    else if (cc.height().type == Style::LengthPercentageAuto::Calc && definite_area_h)
                        inner_h = std::clamp(AdjustForBoxSizing(Rml::ResolveValueOr(cc.height(), it.area_h, 0.f), it.v_pb, cc.box_sizing()), min_h, eff_max_h);
                    else if (stretch_y)
                        inner_h = std::clamp(std::max(0.f, it.area_h - v_edges), min_h, eff_max_h);
                    else
                    {
                        const float outer_h = MeasureItemOuterHeight(it, grid_container_box, inner_w, it.area_w, it.area_h, definite_area_h);
                        inner_h = std::clamp(std::max(0.f, outer_h - v_edges), min_h, eff_max_h);
                    }

                    it.used_w = inner_w;
                    it.used_h = inner_h;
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

    using namespace detail;

    void RegisterProperties()
    {
        RegisterGridParsers();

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
        ctx->ParseContainerProperties();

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
