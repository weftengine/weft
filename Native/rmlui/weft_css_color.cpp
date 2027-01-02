#include "weft_css_internal.h"

namespace weft::css::detail
{
        // ---- Colours ----


        struct NamedColour { std::string_view name; uint32_t rgb; };

        constexpr NamedColour kNamedColours[] = {
            {"aliceblue", 0xf0f8ff}, {"antiquewhite", 0xfaebd7}, {"aqua", 0x00ffff}, {"aquamarine", 0x7fffd4}, {"azure", 0xf0ffff}, {"beige", 0xf5f5dc},
            {"bisque", 0xffe4c4}, {"black", 0x000000}, {"blanchedalmond", 0xffebcd}, {"blue", 0x0000ff}, {"blueviolet", 0x8a2be2}, {"brown", 0xa52a2a},
            {"burlywood", 0xdeb887}, {"cadetblue", 0x5f9ea0}, {"chartreuse", 0x7fff00}, {"chocolate", 0xd2691e}, {"coral", 0xff7f50},
            {"cornflowerblue", 0x6495ed}, {"cornsilk", 0xfff8dc}, {"crimson", 0xdc143c}, {"cyan", 0x00ffff}, {"darkblue", 0x00008b}, {"darkcyan", 0x008b8b},
            {"darkgoldenrod", 0xb8860b}, {"darkgray", 0xa9a9a9}, {"darkgreen", 0x006400}, {"darkgrey", 0xa9a9a9}, {"darkkhaki", 0xbdb76b},
            {"darkmagenta", 0x8b008b}, {"darkolivegreen", 0x556b2f}, {"darkorange", 0xff8c00}, {"darkorchid", 0x9932cc}, {"darkred", 0x8b0000},
            {"darksalmon", 0xe9967a}, {"darkseagreen", 0x8fbc8f}, {"darkslateblue", 0x483d8b}, {"darkslategray", 0x2f4f4f}, {"darkslategrey", 0x2f4f4f},
            {"darkturquoise", 0x00ced1}, {"darkviolet", 0x9400d3}, {"deeppink", 0xff1493}, {"deepskyblue", 0x00bfff}, {"dimgray", 0x696969},
            {"dimgrey", 0x696969}, {"dodgerblue", 0x1e90ff}, {"firebrick", 0xb22222}, {"floralwhite", 0xfffaf0}, {"forestgreen", 0x228b22},
            {"fuchsia", 0xff00ff}, {"gainsboro", 0xdcdcdc}, {"ghostwhite", 0xf8f8ff}, {"gold", 0xffd700}, {"goldenrod", 0xdaa520}, {"gray", 0x808080},
            {"green", 0x008000}, {"greenyellow", 0xadff2f}, {"grey", 0x808080}, {"honeydew", 0xf0fff0}, {"hotpink", 0xff69b4}, {"indianred", 0xcd5c5c},
            {"indigo", 0x4b0082}, {"ivory", 0xfffff0}, {"khaki", 0xf0e68c}, {"lavender", 0xe6e6fa}, {"lavenderblush", 0xfff0f5}, {"lawngreen", 0x7cfc00},
            {"lemonchiffon", 0xfffacd}, {"lightblue", 0xadd8e6}, {"lightcoral", 0xf08080}, {"lightcyan", 0xe0ffff}, {"lightgoldenrodyellow", 0xfafad2},
            {"lightgray", 0xd3d3d3}, {"lightgreen", 0x90ee90}, {"lightgrey", 0xd3d3d3}, {"lightpink", 0xffb6c1}, {"lightsalmon", 0xffa07a},
            {"lightseagreen", 0x20b2aa}, {"lightskyblue", 0x87cefa}, {"lightslategray", 0x778899}, {"lightslategrey", 0x778899},
            {"lightsteelblue", 0xb0c4de}, {"lightyellow", 0xffffe0}, {"lime", 0x00ff00}, {"limegreen", 0x32cd32}, {"linen", 0xfaf0e6}, {"magenta", 0xff00ff},
            {"maroon", 0x800000}, {"mediumaquamarine", 0x66cdaa}, {"mediumblue", 0x0000cd}, {"mediumorchid", 0xba55d3}, {"mediumpurple", 0x9370db},
            {"mediumseagreen", 0x3cb371}, {"mediumslateblue", 0x7b68ee}, {"mediumspringgreen", 0x00fa9a}, {"mediumturquoise", 0x48d1cc},
            {"mediumvioletred", 0xc71585}, {"midnightblue", 0x191970}, {"mintcream", 0xf5fffa}, {"mistyrose", 0xffe4e1}, {"moccasin", 0xffe4b5},
            {"navajowhite", 0xffdead}, {"navy", 0x000080}, {"oldlace", 0xfdf5e6}, {"olive", 0x808000}, {"olivedrab", 0x6b8e23}, {"orange", 0xffa500},
            {"orangered", 0xff4500}, {"orchid", 0xda70d6}, {"palegoldenrod", 0xeee8aa}, {"palegreen", 0x98fb98}, {"paleturquoise", 0xafeeee},
            {"palevioletred", 0xdb7093}, {"papayawhip", 0xffefd5}, {"peachpuff", 0xffdab9}, {"peru", 0xcd853f}, {"pink", 0xffc0cb}, {"plum", 0xdda0dd},
            {"powderblue", 0xb0e0e6}, {"purple", 0x800080}, {"rebeccapurple", 0x663399}, {"red", 0xff0000}, {"rosybrown", 0xbc8f8f}, {"royalblue", 0x4169e1},
            {"saddlebrown", 0x8b4513}, {"salmon", 0xfa8072}, {"sandybrown", 0xf4a460}, {"seagreen", 0x2e8b57}, {"seashell", 0xfff5ee}, {"sienna", 0xa0522d},
            {"silver", 0xc0c0c0}, {"skyblue", 0x87ceeb}, {"slateblue", 0x6a5acd}, {"slategray", 0x708090}, {"slategrey", 0x708090}, {"snow", 0xfffafa},
            {"springgreen", 0x00ff7f}, {"steelblue", 0x4682b4}, {"tan", 0xd2b48c}, {"teal", 0x008080}, {"thistle", 0xd8bfd8}, {"tomato", 0xff6347},
            {"turquoise", 0x40e0d0}, {"violet", 0xee82ee}, {"wheat", 0xf5deb3}, {"white", 0xffffff}, {"whitesmoke", 0xf5f5f5}, {"yellow", 0xffff00},
            {"yellowgreen", 0x9acd32},
        };

        bool LookupNamedColour(std::string_view name, uint32_t& outRgb)
        {
            const auto* begin = std::begin(kNamedColours);
            const auto* end = std::end(kNamedColours);
            const auto* it = std::lower_bound(begin, end, name, [](const NamedColour& c, std::string_view key) { return c.name < key; });
            if (it != end && it->name == name)
            {
                outRgb = it->rgb;
                return true;
            }
            return false;
        }

        double Gamma(double linear) { return linear > 0.0031308 ? 1.055 * std::pow(linear, 1 / 2.4) - 0.055 : 12.92 * linear; }
        double Linear(double channel) { return channel > 0.04045 ? std::pow((channel + 0.055) / 1.055, 2.4) : channel / 12.92; }

        Rgba FromOklab(double l, double a, double b, double alpha)
        {
            const double x = std::pow(l + 0.3963377774 * a + 0.2158037573 * b, 3), y = std::pow(l - 0.1055613458 * a - 0.0638541728 * b, 3),
                         z = std::pow(l - 0.0894841775 * a - 1.2914855480 * b, 3);
            return {Gamma(4.0767416621 * x - 3.3077115913 * y + 0.2309699292 * z), Gamma(-1.2684380046 * x + 2.6097574011 * y - 0.3413193965 * z),
                Gamma(-0.0041960863 * x - 0.7034186147 * y + 1.7076147010 * z), alpha};
        }

        void ToOklab(const Rgba& c, double& l, double& a, double& b)
        {
            const double r = Linear(c.r), g = Linear(c.g), bl = Linear(c.b);
            const double x = std::cbrt(0.4122214708 * r + 0.5363325363 * g + 0.0514459929 * bl), y = std::cbrt(0.2119034982 * r + 0.6806995451 * g + 0.1073969566 * bl),
                         z = std::cbrt(0.0883024619 * r + 0.2817188376 * g + 0.6299787005 * bl);
            l = 0.2104542553 * x + 0.7936177850 * y - 0.0040720468 * z;
            a = 1.9779984951 * x - 2.4285922050 * y + 0.4505937099 * z;
            b = 0.0259040371 * x + 0.7827717662 * y - 0.8086757660 * z;
        }

        // CIE Lab is relative to D50: the matrix adapts to the white of sRGB.
        Rgba FromLab(double l, double a, double b, double alpha)
        {
            const double fy = (l + 16) / 116, fx = a / 500 + fy, fz = fy - b / 200;
            auto inverse = [](double f) { return f * f * f > 216.0 / 24389 ? f * f * f : (116 * f - 16) / (24389.0 / 27); };
            const double x = inverse(fx) * 0.96422, y = inverse(fy), z = inverse(fz) * 0.82521;
            return {Gamma(3.1338561 * x - 1.6168667 * y - 0.4906146 * z), Gamma(-0.9787684 * x + 1.9161415 * y + 0.0334540 * z),
                Gamma(0.0719453 * x - 0.2289914 * y + 1.4052427 * z), alpha};
        }

        double HslChannel(double h, double s, double l, double n)
        {
            const double k = std::fmod(n + h / 30, 12);
            return l - s * std::min(l, 1 - l) * std::max(-1.0, std::min({k - 3, 9 - k, 1.0}));
        }

        // A number or a percentage of `whole`; "none" is 0.
        bool Component(const std::string& text, double whole, double& value)
        {
            if (text == "none")
            {
                value = 0;
                return true;
            }

            std::string unit;
            if (!ParseNumber(text, value, unit) || (!unit.empty() && unit != "%"))
                return false;
            if (unit == "%")
                value = value * whole / 100;
            return std::isfinite(value);
        }

        bool Angle(const std::string& text, double& degrees)
        {
            if (text == "none")
            {
                degrees = 0;
                return true;
            }

            std::string unit;
            if (!ParseNumber(text, degrees, unit))
                return false;
            if (unit == "rad")
                degrees *= 180 / 3.14159265358979323846;
            else if (unit == "grad")
                degrees *= 0.9;
            else if (unit == "turn")
                degrees *= 360;
            else if (!unit.empty() && unit != "deg")
                return false;
            if (!std::isfinite(degrees))
                return false;
            degrees = std::fmod(degrees, 360);
            if (degrees < 0)
                degrees += 360;
            return true;
        }

        bool Colour(std::string_view text, Rgba& colour, int depth);

        bool Mix(const std::vector<std::string>& arguments, Rgba& colour, int depth)
        {
            if (arguments.size() != 3 || (arguments[0] != "in srgb" && arguments[0] != "in oklab"))
                return false;
            Rgba colours[2];
            double share[2] = {-1, -1};
            for (int i = 0; i < 2; i++)
            {
                std::string part;
                for (const std::string& word : Split(arguments[(size_t)i + 1], ' '))
                {
                    double number = 0;
                    std::string unit;
                    if (ParseNumber(word, number, unit) && unit == "%" && share[i] < 0 && number >= 0 && number <= 100)
                        share[i] = number / 100;
                    else
                        part += (part.empty() ? "" : " ") + word;
                }

                if (!Colour(part, colours[i], depth + 1))
                    return false;
            }

            if (share[0] < 0)
                share[0] = share[1] < 0 ? 0.5 : 1 - share[1];
            if (share[1] < 0)
                share[1] = 1 - share[0];
            const double sum = share[0] + share[1];
            if (sum <= 0)
                return false;
            const double second = share[1] / sum, first = 1 - second;
            const bool oklab = arguments[0] == "in oklab";
            double mixed[3] = {0, 0, 0};
            const double alpha = colours[0].a * first + colours[1].a * second;
            for (int i = 0; i < 2; i++)
            {
                double channels[3] = {colours[i].r, colours[i].g, colours[i].b};
                if (oklab)
                    ToOklab(colours[i], channels[0], channels[1], channels[2]);
                // Weighted by alpha, as CSS mixes colours.
                const double weight = (i == 0 ? first : second) * (alpha > 0 ? colours[i].a / alpha : 1);
                for (int k = 0; k < 3; k++)
                    mixed[k] += channels[k] * weight;
            }

            const double total = alpha * std::min(sum, 1.0);
            colour = oklab ? FromOklab(mixed[0], mixed[1], mixed[2], total) : Rgba{mixed[0], mixed[1], mixed[2], total};
            return true;
        }

        bool Colour(std::string_view text, Rgba& colour, int depth)
        {
            const std::string value = Lowered(Trim(text));
            if (value.empty() || depth > kMaxColourDepth)
                return false;
            if (value[0] == '#')
            {
                const size_t length = value.size() - 1;
                if (length != 3 && length != 4 && length != 6 && length != 8)
                    return false;
                double channels[4] = {0, 0, 0, 1};
                const size_t each = length > 4 ? 2 : 1;
                for (size_t i = 0; i < length / each; i++)
                {
                    int number = 0;
                    for (size_t k = 0; k < 2; k++)
                    {
                        const char c = value[1 + i * each + (each == 2 ? k : 0)];
                        const int digit = IsDigit(c) ? c - '0' : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;
                        if (digit < 0)
                            return false;
                        number = number * 16 + digit;
                    }

                    channels[i] = number / 255.0;
                }

                colour = {channels[0], channels[1], channels[2], channels[3]};
                return true;
            }

            const size_t open = value.find('(');
            if (open == std::string::npos)
            {
                if (value == "transparent")
                {
                    colour = {0, 0, 0, 0};
                    return true;
                }

                uint32_t rgb = 0;
                if (!LookupNamedColour(value, rgb))
                    return false;
                colour = {((rgb >> 16) & 0xff) / 255.0, ((rgb >> 8) & 0xff) / 255.0, (rgb & 0xff) / 255.0, 1};
                return true;
            }

            if (value.back() != ')')
                return false;
            const std::string name = value.substr(0, open);
            const std::string inside = value.substr(open + 1, value.size() - open - 2);
            if (name == "color-mix")
                return Mix(Split(inside, ','), colour, depth);

            std::vector<std::string> parts = Split(inside, ',');
            std::string alpha;
            if (parts.size() > 1)
            {
                if ((parts.size() != 3 && parts.size() != 4) || (parts.size() == 4 && parts[3].empty()))
                    return false;
                if (parts.size() == 4)
                {
                    alpha = parts[3];
                    parts.pop_back();
                }
            }
            else
            {
                const std::vector<std::string> sides = Split(inside, '/');
                if (sides.empty() || sides.size() > 2)
                    return false;
                if (sides.size() == 2)
                {
                    alpha = sides[1];
                    if (alpha.empty())
                        return false;
                }

                parts = Split(sides[0], ' ');
            }

            double opacity = 1;
            if (parts.size() != 3 || (!alpha.empty() && !Component(alpha, 1, opacity)))
                return false;
            opacity = std::clamp(opacity, 0.0, 1.0);

            double a = 0, b = 0, c = 0;
            if (name == "rgb" || name == "rgba")
            {
                if (!Component(parts[0], 255, a) || !Component(parts[1], 255, b) || !Component(parts[2], 255, c))
                    return false;
                colour = {a / 255, b / 255, c / 255, opacity};
            }
            else if (name == "hsl" || name == "hsla" || name == "hwb")
            {
                if (!Angle(parts[0], a) || !Component(parts[1], 100, b) || !Component(parts[2], 100, c))
                    return false;
                b = std::clamp(b / 100, 0.0, 1.0);
                c = std::clamp(c / 100, 0.0, 1.0);
                if (name != "hwb")
                    colour = {HslChannel(a, b, c, 0), HslChannel(a, b, c, 8), HslChannel(a, b, c, 4), opacity};
                else if (b + c >= 1)
                    colour = {b / (b + c), b / (b + c), b / (b + c), opacity};
                else
                    colour = {HslChannel(a, 1, 0.5, 0) * (1 - b - c) + b, HslChannel(a, 1, 0.5, 8) * (1 - b - c) + b, HslChannel(a, 1, 0.5, 4) * (1 - b - c) + b, opacity};
            }
            else if (name == "lab" || name == "oklab")
            {
                const bool ok = name == "oklab";
                if (!Component(parts[0], ok ? 1 : 100, a) || !Component(parts[1], ok ? 0.4 : 125, b) || !Component(parts[2], ok ? 0.4 : 125, c))
                    return false;
                a = std::clamp(a, 0.0, ok ? 1.0 : 100.0);
                colour = ok ? FromOklab(a, b, c, opacity) : FromLab(a, b, c, opacity);
            }
            else if (name == "lch" || name == "oklch")
            {
                const bool ok = name == "oklch";
                if (!Component(parts[0], ok ? 1 : 100, a) || !Component(parts[1], ok ? 0.4 : 150, b) || !Angle(parts[2], c))
                    return false;
                a = std::clamp(a, 0.0, ok ? 1.0 : 100.0);
                b = std::max(b, 0.0);
                const double hue = c * 3.14159265358979323846 / 180;
                colour = ok ? FromOklab(a, b * std::cos(hue), b * std::sin(hue), opacity) : FromLab(a, b * std::cos(hue), b * std::sin(hue), opacity);
            }
            else
                return false;
            return true;
        }

        bool IsColour(const std::string& text)
        {
            Rgba colour;
            return Lowered(text) == "currentcolor" || Colour(text, colour, 0);
        }

        // ---- calc() ----

        void WarnMath(weft::calc::Status status, const std::string& value)
        {
            if (g_suppress_math_warnings || status == weft::calc::Status::Ok)
                return;
            const std::string shown = value.substr(0, 200);
            switch (status)
            {
            case weft::calc::Status::MixedUnits: Warn("'" + shown + "' mixes units, which this property does not support"); break;
            case weft::calc::Status::BadUnits: Warn("'" + shown + "' mixes incompatible units in calc()"); break;
            case weft::calc::Status::DivByZero: Warn("'" + shown + "' divides by zero"); break;
            case weft::calc::Status::TooDeep: Warn("'" + shown + "' is nested too deeply"); break;
            case weft::calc::Status::TooComplex: Warn("'" + shown + "' is too complex"); break;
            case weft::calc::Status::NonFinite: Warn("'" + shown + "' produces a value that is not finite"); break;
            case weft::calc::Status::Syntax:
            case weft::calc::Status::Ok: break;
            }
        }

        // Where the next math function begins, at or after `from`; `inside` is past its '('. A function stands on its own: `image(a/max(a).png)` and
        // what url() holds have none.
        size_t FindMath(const std::string& value, size_t from, std::string& name, size_t& inside)
        {
            char quote = 0;
            for (size_t i = from; i < value.size(); i++)
            {
                const char c = value[i];
                if (quote != 0)
                {
                    if (c == '\\')
                        i++;
                    else if (c == quote)
                        quote = 0;
                    continue;
                }

                if (c == '\\')
                    i++;
                else if (c == '"' || c == '\'')
                    quote = c;
                else if (c == '(')
                {
                    size_t start = i;
                    while (start > 0 && IsName(value[start - 1]))
                        start--;
                    name = Lowered(std::string_view(value).substr(start, i - start));
                    const bool math = name == "calc" || name == "min" || name == "max" || name == "clamp";
                    if (math && (start == 0 || IsSpace(value[start - 1]) || value[start - 1] == ',' || value[start - 1] == '('))
                    {
                        // What follows the ')' says whether this was a value or a part of a name.
                        size_t end = i + 1;
                        for (int depth = 1; end < value.size() && depth > 0; end++)
                            depth += value[end] == '(' ? 1 : value[end] == ')' ? -1 : 0;
                        if (end >= value.size() || IsSpace(value[end]) || std::string_view(",)*/+-!").find(value[end]) != std::string_view::npos)
                        {
                            inside = i + 1;
                            return start;
                        }
                    }
                    else if (name == "url" || name == "image")
                    {
                        // Its address is not looked into, even when it contains a filename like min(1).png.
                        size_t at = i + 1;
                        while (at < value.size() && IsSpace(value[at]))
                            at++;
                        if (at < value.size() && value[at] != '"' && value[at] != '\'')
                        {
                            int depth = 1;
                            while (at < value.size() && depth > 0)
                            {
                                if (value[at] == '\\' && at + 1 < value.size())
                                    at += 2;
                                else
                                {
                                    depth += value[at] == '(' ? 1 : value[at] == ')' ? -1 : 0;
                                    at++;
                                }
                            }
                            i = at - 1;
                        }
                    }
                }
            }

            return std::string::npos;
        }

        // ---- Time and easing ----

        bool Time(const std::string& text, float& seconds)
        {
            double number = 0;
            std::string unit;
            if (!ParseNumber(text, number, unit) || (unit != "s" && unit != "ms"))
                return false;
            seconds = (float)(unit == "ms" ? number / 1000 : number);
            return true;
        }

        // A time before the start: RmlUi does not begin part of the way through.
        void CheckDelay(float seconds)
        {
            if (seconds < 0)
                Warn("a negative delay is not supported");
        }

        const char* const kTweenNames[] = {"back", "bounce", "circular", "cubic", "elastic", "exponential", "linear", "quadratic", "quartic", "quintic", "sine"};

        Rml::Tween Bezier(float x1, float y1, float x2, float y2)
        {
            const float curve[4] = {x1, y1, x2, y2};
            return Rml::Tween(Rml::Tween::CubicBezier, curve);
        }

        Rml::Tween EaseTween() { return Bezier(0.25f, 0.1f, 0.25f, 1.f); }

        bool Easing(const std::string& text, Rml::Tween& tween)
        {
            const std::string value = Lowered(text);
            if (value == "linear")
                tween = Rml::Tween(Rml::Tween::Linear, Rml::Tween::Out);
            else if (value == "ease")
                tween = EaseTween();
            else if (value == "ease-in")
                tween = Bezier(0.42f, 0, 1, 1);
            else if (value == "ease-out")
                tween = Bezier(0, 0, 0.58f, 1);
            else if (value == "ease-in-out")
                tween = Bezier(0.42f, 0, 0.58f, 1);
            else if (value == "step-start" || value == "step-end")
            {
                const float curve[4] = {1, value == "step-start" ? 1.f : 0.f, 0, 0};
                tween = Rml::Tween(Rml::Tween::Steps, curve);
            }
            else if (EndsWith(value, ")") && (StartsWith(value, "cubic-bezier(") || StartsWith(value, "steps(")))
            {
                const size_t open = value.find('(');
                const std::vector<std::string> arguments = Split(value.substr(open + 1, value.size() - open - 2), ',');
                if (value[0] == 'c')
                {
                    float curve[4];
                    if (arguments.size() != 4)
                        return false;
                    for (size_t i = 0; i < 4; i++)
                    {
                        double number = 0;
                        std::string unit;
                        if (!ParseNumber(arguments[i], number, unit) || !unit.empty() || ((i == 0 || i == 2) && (number < 0 || number > 1)) || std::fabs(number) > 1000)
                            return false;
                        curve[i] = (float)number;
                    }

                    tween = Rml::Tween(Rml::Tween::CubicBezier, curve);
                }
                else
                {
                    double count = 0;
                    std::string unit;
                    if (arguments.empty() || arguments.size() > 2 || !ParseNumber(arguments[0], count, unit) || !unit.empty() || count != std::floor(count) || count < 1
                        || count > 100000)
                        return false;
                    float kind = 0;
                    if (arguments.size() == 2)
                    {
                        const std::string& jump = arguments[1];
                        if (jump == "start" || jump == "jump-start")
                            kind = 1;
                        else if (jump == "jump-none")
                            kind = 2;
                        else if (jump == "jump-both")
                            kind = 3;
                        else if (jump != "end" && jump != "jump-end")
                            return false;
                    }

                    if (kind == 2 && count < 2)
                        return false;
                    const float curve[4] = {(float)count, kind, 0, 0};
                    tween = Rml::Tween(Rml::Tween::Steps, curve);
                }
            }
            else
            {
                // RmlUi's own names: <curve>-in, -out and -in-out.
                for (size_t i = 0; i < std::size(kTweenNames); i++)
                {
                    const std::string name = kTweenNames[i];
                    const auto type = (Rml::Tween::Type)(Rml::Tween::Back + (int)i);
                    if (value == name + "-in")
                        tween = Rml::Tween(type, Rml::Tween::In);
                    else if (value == name + "-out")
                        tween = Rml::Tween(type, Rml::Tween::Out);
                    else if (value == name + "-in-out")
                        tween = Rml::Tween(type, Rml::Tween::InOut);
                    else
                        continue;
                    return true;
                }

                return false;
            }

            return true;
        }

        // The ids a name in a transition stands for.
        bool PropertyIds(const std::string& name, Rml::PropertyIdSet& ids)
        {
            const std::string lower = Lowered(name);
            const ShorthandId shorthand = Rml::StyleSheetSpecification::GetShorthandId(lower);
            if (lower == "background")
                ids.Insert(PropertyId::BackgroundColor);
            else if (shorthand != ShorthandId::Invalid)
                ids |= Rml::StyleSheetSpecification::GetShorthandUnderlyingProperties(shorthand);
            else if (Rml::StyleSheetSpecification::GetPropertyId(lower) != PropertyId::Invalid)
                ids.Insert(Rml::StyleSheetSpecification::GetPropertyId(lower));
            else
                return false;
            return true;
        }

} // namespace weft::css::detail
