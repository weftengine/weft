#include "weft_calc.h"

#include <algorithm>
#include <cmath>
#include <cstdlib>

namespace weft::calc
{
    namespace
    {
        bool IsSpace(char c) { return c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f'; }
        bool IsDigit(char c) { return c >= '0' && c <= '9'; }
        bool IsAlpha(char c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'); }
        char Lower(char c) { return c >= 'A' && c <= 'Z' ? static_cast<char>(c - 'A' + 'a') : c; }

        std::string Lowered(std::string_view text)
        {
            std::string result(text);
            std::transform(result.begin(), result.end(), result.begin(), Lower);
            return result;
        }

        float ClampFinal(double value)
        {
            if (std::isnan(value))
                return 0.0f;
            if (!std::isfinite(value))
                return value < 0.0 ? -kMaxValue : kMaxValue;
            if (value > static_cast<double>(kMaxValue))
                return kMaxValue;
            if (value < -static_cast<double>(kMaxValue))
                return -kMaxValue;
            return static_cast<float>(value);
        }

        bool ParseNumber(std::string_view text, double& number, std::string& unit)
        {
            size_t i = 0;
            if (i < text.size() && (text[i] == '+' || text[i] == '-'))
                i++;
            size_t digits = 0;
            while (i < text.size() && IsDigit(text[i]))
                i++, digits++;
            if (i < text.size() && text[i] == '.')
            {
                i++;
                while (i < text.size() && IsDigit(text[i]))
                    i++, digits++;
            }

            if (digits == 0)
                return false;
            if (i + 1 < text.size() && (text[i] == 'e' || text[i] == 'E') &&
                (IsDigit(text[i + 1]) || ((text[i + 1] == '+' || text[i + 1] == '-') && i + 2 < text.size() && IsDigit(text[i + 2]))))
            {
                i += 2;
                while (i < text.size() && IsDigit(text[i]))
                    i++;
            }

            number = std::strtod(std::string(text.substr(0, i)).c_str(), nullptr);
            unit = Lowered(text.substr(i));
            return std::isfinite(number) && (unit.empty() || unit == "%" || std::all_of(unit.begin(), unit.end(), IsAlpha));
        }

        double PhysicalFactorToPx(Rml::Unit unit)
        {
            switch (unit)
            {
            case Rml::Unit::PX: return 1.0;
            case Rml::Unit::INCH: return 96.0;
            case Rml::Unit::CM: return 96.0 / 2.54;
            case Rml::Unit::MM: return 96.0 / 25.4;
            case Rml::Unit::PT: return 96.0 / 72.0;
            case Rml::Unit::PC: return 16.0;
            default: return 0.0;
            }
        }

        const char* UnitName(Rml::Unit unit)
        {
            switch (unit)
            {
            case Rml::Unit::PX: return "px";
            case Rml::Unit::PERCENT: return "%";
            case Rml::Unit::DP: return "dp";
            case Rml::Unit::VW: return "vw";
            case Rml::Unit::VH: return "vh";
            case Rml::Unit::VMIN: return "vmin";
            case Rml::Unit::VMAX: return "vmax";
            case Rml::Unit::EM: return "em";
            case Rml::Unit::REM: return "rem";
            case Rml::Unit::INCH: return "in";
            case Rml::Unit::CM: return "cm";
            case Rml::Unit::MM: return "mm";
            case Rml::Unit::PT: return "pt";
            case Rml::Unit::PC: return "pc";
            default: return "";
            }
        }

        bool LookupLengthUnit(const std::string& unit_str, Rml::Unit& out_unit, double& out_scale)
        {
            out_scale = 1.0;
            if (unit_str == "px")
                out_unit = Rml::Unit::PX;
            else if (unit_str == "in")
                out_unit = Rml::Unit::INCH;
            else if (unit_str == "cm")
                out_unit = Rml::Unit::CM;
            else if (unit_str == "mm")
                out_unit = Rml::Unit::MM;
            else if (unit_str == "q")
            {
                out_unit = Rml::Unit::MM;
                out_scale = 0.25;
            }
            else if (unit_str == "pt")
                out_unit = Rml::Unit::PT;
            else if (unit_str == "pc")
                out_unit = Rml::Unit::PC;
            else if (unit_str == "dp")
                out_unit = Rml::Unit::DP;
            else if (unit_str == "em")
                out_unit = Rml::Unit::EM;
            else if (unit_str == "rem")
                out_unit = Rml::Unit::REM;
            else if (unit_str == "vw")
                out_unit = Rml::Unit::VW;
            else if (unit_str == "vh")
                out_unit = Rml::Unit::VH;
            else if (unit_str == "vmin")
                out_unit = Rml::Unit::VMIN;
            else if (unit_str == "vmax")
                out_unit = Rml::Unit::VMAX;
            else
                return false;
            return true;
        }

        double ResolveLengthLeaf(const Node& node, const Context& ctx)
        {
            switch (node.unit)
            {
            case Rml::Unit::PX: return node.value;
            case Rml::Unit::EM: return node.value * (ctx.em_uses_percent_base ? ctx.percent_base : ctx.font_size);
            case Rml::Unit::REM: return node.value * ctx.document_font_size;
            case Rml::Unit::DP: return node.value * ctx.dp_ratio;
            case Rml::Unit::VW: return node.value * ctx.viewport.x * 0.01;
            case Rml::Unit::VH: return node.value * ctx.viewport.y * 0.01;
            case Rml::Unit::VMIN: return node.value * std::min(ctx.viewport.x, ctx.viewport.y) * 0.01;
            case Rml::Unit::VMAX: return node.value * std::max(ctx.viewport.x, ctx.viewport.y) * 0.01;
            case Rml::Unit::INCH:
            case Rml::Unit::CM:
            case Rml::Unit::MM:
            case Rml::Unit::PT:
            case Rml::Unit::PC: return node.value * PhysicalFactorToPx(node.unit) * ctx.dp_ratio;
            default: return 0.0;
            }
        }

        double ApplyBinary(Op op, double a, double b)
        {
            switch (op)
            {
            case Op::Add: return a + b;
            case Op::Sub: return a - b;
            case Op::Mul: return a * b;
            case Op::Div: return b == 0.0 ? 0.0 : a / b;
            case Op::Min: return (std::isnan(a) || std::isnan(b)) ? std::numeric_limits<double>::quiet_NaN() : std::min(a, b);
            case Op::Max: return (std::isnan(a) || std::isnan(b)) ? std::numeric_limits<double>::quiet_NaN() : std::max(a, b);
            default: return 0.0;
            }
        }

        struct Ref
        {
            uint16_t index = 0;
            bool is_number = false;
            bool is_const = false;
            double const_value = 0.0;
            Rml::Unit const_unit = Rml::Unit::UNKNOWN; // for single-unit constant lengths or PERCENT
        };

        class Parser
        {
        public:
            explicit Parser(std::string_view text) : text(text)
            {
                nodes.reserve(16);
            }

            size_t at = 0;
            std::vector<Node> nodes;
            Rml::Units unit_mask = Rml::Unit::UNKNOWN;
            bool has_percent = false;
            bool has_px = false;
            Status status = Status::Ok;

            bool Function(const std::string& name, Ref& result, int depth)
            {
                if (depth > kMaxDepth)
                    return Fail(Status::TooDeep);

                std::vector<Ref> args;
                for (;;)
                {
                    Ref arg;
                    if (!Sum(arg, depth))
                        return false;
                    args.push_back(arg);
                    SkipSpace();
                    if (at < text.size() && text[at] == ',')
                    {
                        if (args.size() >= kMaxArgs)
                            return Fail(Status::TooComplex);
                        at++;
                        continue;
                    }
                    break;
                }

                if (at >= text.size() || text[at] != ')')
                    return Fail(Status::Syntax);
                at++;

                if (name == "calc" || name.empty())
                {
                    if (args.size() != 1)
                        return Fail(Status::Syntax);
                    result = args[0];
                    return true;
                }

                if (name == "clamp")
                {
                    if (args.size() != 3)
                        return Fail(Status::Syntax);
                    Ref inner;
                    if (!CombineMinMax(Op::Min, args[1], args[2], inner))
                        return false;
                    return CombineMinMax(Op::Max, args[0], inner, result);
                }

                const Op op = (name == "min") ? Op::Min : Op::Max;
                result = args[0];
                for (size_t i = 1; i < args.size(); i++)
                {
                    Ref combined;
                    if (!CombineMinMax(op, result, args[i], combined))
                        return false;
                    result = combined;
                }
                return true;
            }

        private:
            std::string_view text;

            bool Fail(Status s)
            {
                if (status == Status::Ok)
                    status = s;
                return false;
            }

            void SkipSpace()
            {
                while (at < text.size() && IsSpace(text[at]))
                    at++;
            }

            bool Push(const Node& node, uint16_t& out_index)
            {
                if (nodes.size() >= kMaxNodes)
                    return Fail(Status::TooComplex);
                out_index = static_cast<uint16_t>(nodes.size());
                nodes.push_back(node);
                return true;
            }

            static bool CanFoldLengths(Rml::Unit a, Rml::Unit b, Rml::Unit& out_unit, double& scale_a, double& scale_b)
            {
                scale_a = 1.0;
                scale_b = 1.0;
                if (a == b)
                {
                    out_unit = a;
                    return true;
                }
                if (Rml::Any(a & Rml::Unit::PPI_UNIT) && Rml::Any(b & Rml::Unit::PPI_UNIT))
                {
                    // Stay in inches so mixed expressions keep dp_ratio scaling.
                    out_unit = Rml::Unit::INCH;
                    scale_a = PhysicalFactorToPx(a) / 96.0;
                    scale_b = PhysicalFactorToPx(b) / 96.0;
                    return true;
                }
                return false;
            }

            bool CombineAdditive(Op op, const Ref& a, const Ref& b, Ref& out)
            {
                if (a.is_number != b.is_number)
                    return Fail(Status::BadUnits);

                if (a.is_number)
                {
                    if (a.is_const && b.is_const)
                    {
                        const double v = ApplyBinary(op, a.const_value, b.const_value);
                        if (!std::isfinite(v))
                            return Fail(Status::NonFinite);
                        Node n;
                        n.op = Op::Number;
                        n.value = v;
                        uint16_t idx = 0;
                        if (!Push(n, idx))
                            return false;
                        out = {idx, true, true, v, Rml::Unit::UNKNOWN};
                        return true;
                    }
                    Node n;
                    n.op = op;
                    n.left = a.index;
                    n.right = b.index;
                    uint16_t idx = 0;
                    if (!Push(n, idx))
                        return false;
                    out = {idx, true, false, 0.0, Rml::Unit::UNKNOWN};
                    return true;
                }

                // Both are LengthPercentage. Try constant folding when they share a compatible unit family.
                if (a.is_const && b.is_const)
                {
                    Rml::Unit folded_unit = Rml::Unit::UNKNOWN;
                    double sa = 1.0, sb = 1.0;
                    if (CanFoldLengths(a.const_unit, b.const_unit, folded_unit, sa, sb))
                    {
                        const double v = ApplyBinary(op, a.const_value * sa, b.const_value * sb);
                        if (!std::isfinite(v))
                            return Fail(Status::NonFinite);
                        Node n;
                        n.op = (folded_unit == Rml::Unit::PERCENT) ? Op::Percent : Op::Length;
                        n.unit = folded_unit;
                        n.value = v;
                        uint16_t idx = 0;
                        if (!Push(n, idx))
                            return false;
                        out = {idx, false, true, v, folded_unit};
                        return true;
                    }
                }

                Node n;
                n.op = op;
                n.left = a.index;
                n.right = b.index;
                uint16_t idx = 0;
                if (!Push(n, idx))
                    return false;
                out = {idx, false, false, 0.0, Rml::Unit::UNKNOWN};
                return true;
            }

            bool CombineMinMax(Op op, const Ref& a, const Ref& b, Ref& out)
            {
                return CombineAdditive(op, a, b, out);
            }

            bool Sum(Ref& result, int depth)
            {
                if (!Product(result, depth))
                    return false;
                for (;;)
                {
                    const size_t before = at;
                    SkipSpace();
                    // '+' and '-' require surrounding whitespace in CSS math expressions.
                    if (at == before || at + 1 >= text.size() || (text[at] != '+' && text[at] != '-') || !IsSpace(text[at + 1]))
                        return true;
                    const Op op = (text[at] == '-') ? Op::Sub : Op::Add;
                    at++;
                    Ref next;
                    if (!Product(next, depth))
                        return false;
                    Ref combined;
                    if (!CombineAdditive(op, result, next, combined))
                        return false;
                    result = combined;
                }
            }

            bool Product(Ref& result, int depth)
            {
                if (!Factor(result, depth))
                    return false;
                for (;;)
                {
                    const size_t before = at;
                    SkipSpace();
                    if (at >= text.size() || (text[at] != '*' && text[at] != '/'))
                    {
                        at = before;
                        return true;
                    }
                    const bool divide = (text[at] == '/');
                    at++;
                    Ref next;
                    if (!Factor(next, depth))
                        return false;

                    if (divide)
                    {
                        if (!next.is_number)
                            return Fail(Status::BadUnits);
                        if (next.is_const && next.const_value == 0.0)
                            return Fail(Status::DivByZero);

                        if (result.is_const && next.is_const)
                        {
                            const double v = result.const_value / next.const_value;
                            if (!std::isfinite(v))
                                return Fail(Status::NonFinite);
                            Node n;
                            n.op = result.is_number ? Op::Number : (result.const_unit == Rml::Unit::PERCENT ? Op::Percent : Op::Length);
                            n.unit = result.const_unit;
                            n.value = v;
                            uint16_t idx = 0;
                            if (!Push(n, idx))
                                return false;
                            result = {idx, result.is_number, true, v, result.const_unit};
                        }
                        else
                        {
                            Node n;
                            n.op = Op::Div;
                            n.left = result.index;
                            n.right = next.index;
                            uint16_t idx = 0;
                            if (!Push(n, idx))
                                return false;
                            result = {idx, result.is_number, false, 0.0, Rml::Unit::UNKNOWN};
                        }
                    }
                    else
                    {
                        if (!result.is_number && !next.is_number)
                            return Fail(Status::BadUnits);

                        const bool out_number = (result.is_number && next.is_number);
                        if (result.is_const && next.is_const)
                        {
                            const double v = result.const_value * next.const_value;
                            if (!std::isfinite(v))
                                return Fail(Status::NonFinite);
                            const Rml::Unit out_unit = out_number ? Rml::Unit::UNKNOWN : (result.is_number ? next.const_unit : result.const_unit);
                            Node n;
                            n.op = out_number ? Op::Number : (out_unit == Rml::Unit::PERCENT ? Op::Percent : Op::Length);
                            n.unit = out_unit;
                            n.value = v;
                            uint16_t idx = 0;
                            if (!Push(n, idx))
                                return false;
                            result = {idx, out_number, true, v, out_unit};
                        }
                        else
                        {
                            Node n;
                            n.op = Op::Mul;
                            n.left = result.index;
                            n.right = next.index;
                            uint16_t idx = 0;
                            if (!Push(n, idx))
                                return false;
                            result = {idx, out_number, false, 0.0, Rml::Unit::UNKNOWN};
                        }
                    }
                }
            }

            bool Factor(Ref& result, int depth)
            {
                SkipSpace();
                if (at >= text.size())
                    return Fail(Status::Syntax);
                if (text[at] == '(')
                {
                    at++;
                    return Function("", result, depth + 1);
                }

                size_t end = at;
                if (text[end] == '+' || text[end] == '-')
                    end++;
                while (end < text.size() && (IsDigit(text[end]) || text[end] == '.'))
                    end++;
                if (end + 1 < text.size() && (text[end] == 'e' || text[end] == 'E') &&
                    (IsDigit(text[end + 1]) || text[end + 1] == '+' || text[end + 1] == '-'))
                    end += 2;
                while (end < text.size() && (IsAlpha(text[end]) || IsDigit(text[end]) || text[end] == '%'))
                    end++;

                if (end < text.size() && text[end] == '(')
                {
                    const std::string name = Lowered(text.substr(at, end - at));
                    if (name != "calc" && name != "min" && name != "max" && name != "clamp")
                        return Fail(Status::Syntax);
                    at = end + 1;
                    return Function(name, result, depth + 1);
                }

                double value = 0.0;
                std::string unit_str;
                if (!ParseNumber(text.substr(at, end - at), value, unit_str))
                    return Fail(Status::Syntax);
                at = end;

                Node n;
                if (unit_str.empty())
                {
                    n.op = Op::Number;
                    n.value = value;
                    uint16_t idx = 0;
                    if (!Push(n, idx))
                        return false;
                    result = {idx, true, true, value, Rml::Unit::UNKNOWN};
                    return true;
                }

                if (unit_str == "%")
                {
                    has_percent = true;
                    unit_mask = unit_mask | Rml::Unit::PERCENT;
                    n.op = Op::Percent;
                    n.unit = Rml::Unit::PERCENT;
                    n.value = value;
                    uint16_t idx = 0;
                    if (!Push(n, idx))
                        return false;
                    result = {idx, false, true, value, Rml::Unit::PERCENT};
                    return true;
                }

                Rml::Unit unit = Rml::Unit::UNKNOWN;
                double scale = 1.0;
                if (!LookupLengthUnit(unit_str, unit, scale))
                    return Fail(Status::BadUnits);

                value *= scale;
                if (!std::isfinite(value))
                    return Fail(Status::NonFinite);

                if (unit == Rml::Unit::PX)
                    has_px = true;
                unit_mask = unit_mask | unit;

                n.op = Op::Length;
                n.unit = unit;
                n.value = value;
                uint16_t idx = 0;
                if (!Push(n, idx))
                    return false;
                result = {idx, false, true, value, unit};
                return true;
            }
        };
    } // namespace

    Status ParseFunction(std::string_view text, const std::string& name, size_t& consumed, double& folded_value, std::string& folded_unit,
        ExprPtr* out_expr, std::string_view full_source)
    {
        if (out_expr)
            out_expr->reset();
        folded_value = 0.0;
        folded_unit.clear();
        consumed = 0;

        if (text.size() > kMaxExprBytes)
            return Status::TooComplex;

        Parser parser(text);
        Ref root;
        if (!parser.Function(name, root, 0))
            return parser.status == Status::Ok ? Status::Syntax : parser.status;
        consumed = parser.at;

        if (root.is_const)
        {
            if (!std::isfinite(root.const_value))
                return Status::NonFinite;
            folded_value = root.const_value;
            if (root.is_number)
            {
                folded_unit.clear();
            }
            else if (Rml::Any(root.const_unit & Rml::Unit::PPI_UNIT) && !parser.has_px)
            {
                // Preserve physical scaling when no explicit px unit was mixed in.
                folded_value = root.const_value * PhysicalFactorToPx(root.const_unit) / 96.0;
                folded_unit = "in";
            }
            else
            {
                folded_unit = UnitName(root.const_unit);
            }
            return Status::Ok;
        }

        if (!out_expr)
            return Status::MixedUnits;

        auto expr = std::make_shared<Expr>();
        expr->nodes = std::move(parser.nodes);
        expr->unit_mask = parser.unit_mask;
        expr->has_percent = parser.has_percent;
        expr->is_number = root.is_number;
        expr->source.assign(full_source.data(), full_source.size());
        *out_expr = std::move(expr);
        return Status::Ok;
    }

    ExprPtr ResolveLengths(const Expr& expr, const Context& ctx, float& out_constant, bool& out_is_constant)
    {
        out_constant = 0.0f;
        out_is_constant = false;

        if (expr.nodes.empty() || expr.nodes.size() > kMaxNodes)
            return nullptr;

        if (!expr.has_percent)
        {
            out_constant = Evaluate(expr, ctx);
            out_is_constant = true;
            return nullptr;
        }

        auto resolved = std::make_shared<Expr>();
        resolved->nodes.reserve(expr.nodes.size());
        resolved->unit_mask = Rml::Unit::PERCENT | Rml::Unit::PX;
        resolved->has_percent = true;
        resolved->is_number = expr.is_number;
        resolved->source = expr.source;

        for (const Node& src : expr.nodes)
        {
            Node dst = src;
            if (dst.op == Op::Length)
            {
                dst.value = ResolveLengthLeaf(src, ctx);
                dst.unit = Rml::Unit::PX;
            }
            resolved->nodes.push_back(dst);
        }
        return resolved;
    }

    float Evaluate(const Expr& expr, const Context& ctx)
    {
        if (expr.nodes.empty() || expr.nodes.size() > kMaxNodes)
            return 0.0f;

        double values[kMaxNodes];
        const size_t count = expr.nodes.size();
        for (size_t i = 0; i < count; i++)
        {
            const Node& node = expr.nodes[i];
            switch (node.op)
            {
            case Op::Number: values[i] = node.value; break;
            case Op::Length: values[i] = ResolveLengthLeaf(node, ctx); break;
            case Op::Percent: values[i] = node.value * 0.01 * static_cast<double>(ctx.percent_base); break;
            case Op::Add:
            case Op::Sub:
            case Op::Mul:
            case Op::Div:
            case Op::Min:
            case Op::Max:
                if (node.left >= i || node.right >= i)
                    return 0.0f;
                values[i] = ApplyBinary(node.op, values[node.left], values[node.right]);
                break;
            }
        }
        return ClampFinal(values[count - 1]);
    }

    float EvaluateResolved(const Expr& expr, float base_value)
    {
        if (expr.nodes.empty() || expr.nodes.size() > kMaxNodes)
            return 0.0f;

        double values[kMaxNodes];
        const size_t count = expr.nodes.size();
        const double base = static_cast<double>(base_value);
        for (size_t i = 0; i < count; i++)
        {
            const Node& node = expr.nodes[i];
            switch (node.op)
            {
            case Op::Number:
            case Op::Length: values[i] = node.value; break;
            case Op::Percent: values[i] = node.value * 0.01 * base; break;
            case Op::Add:
            case Op::Sub:
            case Op::Mul:
            case Op::Div:
            case Op::Min:
            case Op::Max:
                if (node.left >= i || node.right >= i)
                    return 0.0f;
                values[i] = ApplyBinary(node.op, values[node.left], values[node.right]);
                break;
            }
        }
        return ClampFinal(values[count - 1]);
    }

    std::string SourceOf(const void* expr)
    {
        if (!expr)
            return {};
        return static_cast<const Expr*>(expr)->source;
    }
} // namespace weft::calc
