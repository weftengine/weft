#include "weft_grid_internal.h"

namespace weft::grid::detail
{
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

} // namespace weft::grid::detail
