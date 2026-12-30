#pragma once

#include <cstddef>
#include <cstdint>
#include <memory>
#include <string>
#include <string_view>
#include <vector>

#include <RmlUi/Core/Types.h>
#include <RmlUi/Core/Unit.h>

namespace weft::calc
{
    // Style sheets can come from untrusted mods: keep depth, size, and evaluation strictly bounded.
    constexpr int kMaxDepth = 32;
    constexpr size_t kMaxNodes = 256;
    constexpr size_t kMaxArgs = 64;
    constexpr size_t kMaxExprBytes = 8192;
    constexpr float kMaxValue = 33554432.0f; // 2^25 px, matching weft::css::Limit

    enum class Op : uint8_t
    {
        Number,  // dimensionless number in `value`
        Length,  // length in `value` with `unit` (PX, EM, REM, DP, VW, VH, VMIN, VMAX, INCH, CM, MM, PT, PC)
        Percent, // percentage in `value` (100.0 = 100%)
        Add,     // nodes[left] + nodes[right]
        Sub,     // nodes[left] - nodes[right]
        Mul,     // nodes[left] * nodes[right]
        Div,     // nodes[left] / nodes[right]
        Min,     // min(nodes[left], nodes[right])
        Max,     // max(nodes[left], nodes[right])
    };

    struct Node
    {
        Op op = Op::Number;
        Rml::Unit unit = Rml::Unit::UNKNOWN;
        uint16_t left = 0;
        uint16_t right = 0;
        double value = 0.0;

        bool operator==(const Node& other) const
        {
            return op == other.op && unit == other.unit && left == other.left && right == other.right && value == other.value;
        }
    };

    // Immutable post-order expression tree. Every child index is strictly less than its parent index,
    // so evaluation is a single non-recursive loop using a fixed-size stack buffer.
    struct Expr
    {
        std::vector<Node> nodes;
        Rml::Units unit_mask = Rml::Unit::UNKNOWN;
        bool has_percent = false;
        bool is_number = false;
        std::string source;

        bool operator==(const Expr& other) const
        {
            return is_number == other.is_number && has_percent == other.has_percent && unit_mask == other.unit_mask &&
                source == other.source && nodes == other.nodes;
        }
    };

    using ExprPtr = std::shared_ptr<const Expr>;

    struct Context
    {
        float font_size = 0.f;
        float document_font_size = 12.f;
        float dp_ratio = 1.f;
        Rml::Vector2f viewport{1.f, 1.f};
        float percent_base = 0.f;
        bool em_uses_percent_base = false; // true for font-size, where both em and % refer to parent font size
    };

    enum class Status : uint8_t
    {
        Ok,
        MixedUnits,
        BadUnits,
        DivByZero,
        TooDeep,
        TooComplex,
        NonFinite,
        Syntax,
    };

    // Parses one math function call whose name is `name` ("calc", "min", "max", "clamp") and whose text starts
    // immediately after its '('. Sets `consumed` to the index just past the matching ')'.
    // Constant expressions (pure numbers, pure percentages, or a single compatible length unit family) fold into
    // `folded_value` and `folded_unit`, leaving `out_expr` empty.
    // Mixed length-percentage or mixed-length-unit expressions are returned via `*out_expr` when `out_expr` is
    // non-null; otherwise Status::MixedUnits is returned.
    Status ParseFunction(std::string_view text, const std::string& name, size_t& consumed, double& folded_value, std::string& folded_unit,
        ExprPtr* out_expr, std::string_view full_source);

    // Resolves all Length leaves to Unit::PX using `ctx`.
    // When no Percent leaf remains, sets `out_is_constant = true`, writes the clamped result into `out_constant`,
    // and returns nullptr. Otherwise returns an expression containing only Number, Percent, and PX leaves.
    ExprPtr ResolveLengths(const Expr& expr, const Context& ctx, float& out_constant, bool& out_is_constant);

    // Evaluates `expr` non-recursively using `ctx`, clamping the final result to [-kMaxValue, kMaxValue].
    float Evaluate(const Expr& expr, const Context& ctx);

    // Evaluates an expression previously returned by ResolveLengths against `base_value`.
    float EvaluateResolved(const Expr& expr, float base_value);

    // Returns the original CSS text of a `const Expr*` stored as `const void*`.
    std::string SourceOf(const void* expr);
} // namespace weft::calc
