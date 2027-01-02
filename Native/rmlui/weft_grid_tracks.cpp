#include "weft_grid_internal.h"

namespace weft::grid::detail
{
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

} // namespace weft::grid::detail
