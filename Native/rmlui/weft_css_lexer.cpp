#include "weft_css_internal.h"

namespace weft::css::detail
{
        // ---- Text ----

        bool IsSpace(char c) { return c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f'; }
        bool IsDigit(char c) { return c >= '0' && c <= '9'; }
        bool IsAlpha(char c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z'); }
        bool IsName(char c) { return IsAlpha(c) || IsDigit(c) || c == '-' || c == '_' || (unsigned char)c >= 0x80; }
        char Lower(char c) { return c >= 'A' && c <= 'Z' ? (char)(c - 'A' + 'a') : c; }

        std::string Lowered(std::string_view text)
        {
            std::string result(text);
            std::transform(result.begin(), result.end(), result.begin(), Lower);
            return result;
        }

        std::string_view Trim(std::string_view text)
        {
            while (!text.empty() && IsSpace(text.front()))
                text.remove_prefix(1);
            while (!text.empty() && IsSpace(text.back()))
                text.remove_suffix(1);
            return text;
        }

        bool StartsWith(std::string_view text, std::string_view start) { return text.substr(0, start.size()) == start; }
        bool EndsWith(std::string_view text, std::string_view end) { return text.size() >= end.size() && text.substr(text.size() - end.size()) == end; }

        // The parts of `text` between `separator` (a space stands for any white space, and empty parts are left out), not looking inside quotes and parentheses.
        std::vector<std::string> Split(std::string_view text, char separator)
        {
            std::vector<std::string> parts;
            std::string part;
            weft::css_tokens::CssScanner scan;
            auto submit = [&] {
                std::string_view trimmed = Trim(part);
                if (separator != ' ' || !trimmed.empty())
                    parts.emplace_back(trimmed);
                part.clear();
            };
            for (size_t i = 0; i < text.size(); i++)
            {
                const char c = text[i];
                if (c == '\\' && i + 1 < text.size())
                {
                    part += c;
                    part += text[++i];
                    continue;
                }

                if (scan.AtTopLevel() && (c == separator || (separator == ' ' && IsSpace(c))))
                {
                    submit();
                    continue;
                }

                scan.Step(c);
                part += c;
            }

            submit();
            return parts;
        }

        // The character that the escape at `at` (a backslash) stands for, and `at` to past it.
        std::string Escape(std::string_view text, size_t& at)
        {
            at++;
            if (at >= text.size())
                return "\\";
            auto hex = [](char c) { return IsDigit(c) ? c - '0' : Lower(c) >= 'a' && Lower(c) <= 'f' ? Lower(c) - 'a' + 10 : -1; };
            if (hex(text[at]) < 0)
            {
                // A line end after a backslash goes on with the next line.
                const char c = text[at++];
                return c == '\n' ? std::string() : std::string(1, c);
            }

            uint32_t point = 0;
            for (int i = 0; i < 6 && at < text.size() && hex(text[at]) >= 0; i++)
                point = point * 16 + (uint32_t)hex(text[at++]);
            if (at < text.size() && IsSpace(text[at]))
                at++;
            if (point == 0 || point > 0x10FFFF || (point >= 0xD800 && point < 0xE000))
                point = 0xFFFD;

            std::string out;
            if (point < 0x80)
                out += (char)point;
            else
            {
                const int more = point < 0x800 ? 1 : point < 0x10000 ? 2 : 3;
                out += (char)((0xFF << (7 - more)) | (point >> (6 * more)));
                for (int i = more - 1; i >= 0; i--)
                    out += (char)(0x80 | ((point >> (6 * i)) & 0x3F));
            }

            return out;
        }

        // A name, a string or an address with its escapes read.
        std::string Unescaped(std::string_view text)
        {
            std::string out;
            out.reserve(text.size());
            for (size_t i = 0; i < text.size();)
            {
                if (text[i] == '\\')
                    out += Escape(text, i);
                else
                    out += text[i++];
            }

            return out;
        }

        // A selector or a value with the escapes read that stand for a part of a name: `c\6f lor` is `color`. An escaped ':' or ')' stays as written, since
        // it is not what the character alone is, and strings and url() keep theirs for those that read them.
        std::string UnescapedNames(std::string_view text)
        {
            if (text.find('\\') == std::string_view::npos)
                return std::string(text);
            std::string out;
            char quote = 0;
            int urlDepth = 0;
            for (size_t i = 0; i < text.size();)
            {
                const char c = text[i];
                if (c == '\\')
                {
                    const size_t from = i;
                    const std::string read = Escape(text, i);
                    if (quote == 0 && urlDepth == 0 && !read.empty() && IsName(read[0]))
                        out += read;
                    else
                        out += text.substr(from, i - from);
                    continue;
                }

                if (urlDepth > 0)
                {
                    if (c == '(')
                        urlDepth++;
                    else if (c == ')')
                        urlDepth--;
                }
                else if (quote != 0)
                    quote = c == quote ? 0 : quote;
                else if (c == '"' || c == '\'')
                    quote = c;
                else if (c == '(' && out.size() >= 3 && Lowered(std::string_view(out).substr(out.size() - 3)) == "url")
                {
                    const size_t start = out.size() - 3;
                    if (start == 0 || !IsName(out[start - 1]))
                        urlDepth = 1;
                }
                out += c;
                i++;
            }

            return out;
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
            if (i + 1 < text.size() && (text[i] == 'e' || text[i] == 'E')
                && (IsDigit(text[i + 1]) || ((text[i + 1] == '+' || text[i + 1] == '-') && i + 2 < text.size() && IsDigit(text[i + 2]))))
            {
                i += 2;
                while (i < text.size() && IsDigit(text[i]))
                    i++;
            }

            number = std::strtod(std::string(text.substr(0, i)).c_str(), nullptr);
            unit = Lowered(text.substr(i));
            return std::isfinite(number) && (unit.empty() || unit == "%" || std::all_of(unit.begin(), unit.end(), IsAlpha));
        }

        std::string Number(double value)
        {
            char buffer[32];
            std::snprintf(buffer, sizeof(buffer), "%.7g", value);
            return buffer;
        }

        // ---- Warnings ----

        Current& PlaceState() { thread_local Current v; return v; }
        std::unordered_map<std::string, std::unordered_set<size_t>>& WarningsState() { thread_local std::unordered_map<std::string, std::unordered_set<size_t>> v; return v; }
        size_t& DeclarationsState() { thread_local size_t v = 0; return v; }
        bool& SuppressMathWarnings() { thread_local bool v = false; return v; }
        size_t& SubstitutionsState() { thread_local size_t v = 0; return v; }
        int& SubstitutionDepthState() { thread_local int v = 0; return v; }

        // ---- Style sheet text ----

        enum class Kind : uint8_t
        {
            Code,   // may be a part of the structure
            Quoted, // in a string, in url() or escaped
            Bad,    // damages the declaration it is in
        };

        // What stands for a comment: it separates two tokens without being white space, so `div/**/.a` is one compound selector.
        constexpr char kComment = '\x05';

        // The text without comments, and what each character of it is.
        struct Lexed
        {
            std::string text;
            std::vector<Kind> kinds;

            void Add(char c, Kind kind)
            {
                text += c;
                kinds.push_back(kind);
            }
        };

        Lexed Lex(std::string_view written)
        {
            // Lines end in a line feed, however the file ends them.
            std::string normal;
            normal.reserve(written.size());
            for (size_t i = 0; i < written.size(); i++)
            {
                const char c = written[i];
                if (c != '\r' && c != '\f')
                    normal += c;
                else if (c == '\f' || i + 1 == written.size() || written[i + 1] != '\n')
                    normal += '\n';
            }

            std::string_view css = normal;
            Lexed result;
            result.text.reserve(css.size());
            result.kinds.reserve(css.size());
            if (StartsWith(css, "\xEF\xBB\xBF"))
                css.remove_prefix(3);

            auto clean = [](char c) { return (unsigned char)c < 0x20 && c != '\n' && c != '\t' ? ' ' : c; };
            for (size_t i = 0; i < css.size();)
            {
                const char c = css[i];
                if (c == '/' && i + 1 < css.size() && css[i + 1] == '*')
                {
                    const size_t end = css.find("*/", i + 2);
                    const size_t stop = end == std::string_view::npos ? css.size() : end + 2;
                    result.Add(kComment, Kind::Code);
                    for (; i < stop; i++)
                        if (css[i] == '\n')
                            result.Add('\n', Kind::Code);
                }
                else if (c == '\\' && i + 1 < css.size())
                {
                    result.Add(c, Kind::Quoted);
                    result.Add(clean(css[i + 1]), Kind::Quoted);
                    i += 2;
                }
                else if (c == '"' || c == '\'')
                {
                    const size_t opening = result.text.size();
                    result.Add(c, Kind::Quoted);
                    bool closed = false;
                    for (i++; i < css.size() && css[i] != '\n'; i++)
                    {
                        if (css[i] == '\\' && i + 1 < css.size())
                        {
                            result.Add('\\', Kind::Quoted);
                            result.Add(clean(css[++i]), Kind::Quoted);
                            continue;
                        }

                        result.Add(clean(css[i]), Kind::Quoted);
                        if (css[i] == c)
                        {
                            closed = true;
                            i++;
                            break;
                        }
                    }

                    if (!closed)
                        result.kinds[opening] = Kind::Bad;
                }
                else if ((c == 'u' || c == 'U') && css.size() - i > 4 && Lower(css[i + 1]) == 'r' && Lower(css[i + 2]) == 'l' && css[i + 3] == '('
                    && (i == 0 || !IsName(css[i - 1])))
                {
                    size_t j = i + 4;
                    while (j < css.size() && IsSpace(css[j]))
                        j++;
                    if (j < css.size() && (css[j] == '"' || css[j] == '\''))
                    {
                        for (; i < j; i++)
                            result.Add(clean(css[i]), Kind::Code);
                        continue;
                    }

                    // An address without quotes: nothing in it is a comment or ends a declaration.
                    for (size_t end = i + 4; i < end; i++)
                        result.Add(css[i], Kind::Code);
                    int url_depth = 1;
                    for (; i < css.size() && url_depth > 0 && css[i] != '\n' && css[i] != '}'; i++)
                    {
                        if (css[i] == ')' && url_depth == 1)
                            break; // Let the closing delimiter be code, as the rest of the lexer expects.
                        result.Add(clean(css[i]), Kind::Quoted);
                        if (css[i] == '\\' && i + 1 < css.size() && css[i + 1] != '\n')
                            result.Add(clean(css[++i]), Kind::Quoted);
                        else if (css[i] == '(')
                            url_depth++;
                        else if (css[i] == ')')
                            url_depth--;
                    }
                }
                else
                {
                    result.Add(clean(c), Kind::Code);
                    i++;
                }
            }

            // A parenthesis or a bracket that is never closed damages its declaration and hides nothing of what follows.
            std::vector<size_t> open;
            for (size_t i = 0; i < result.text.size(); i++)
            {
                if (result.kinds[i] != Kind::Code)
                    continue;
                const char c = result.text[i];
                if (c == '(' || c == '[' || c == '{')
                    open.push_back(i);
                else if (c == ')' || c == ']')
                {
                    if (!open.empty() && result.text[open.back()] == (c == ')' ? '(' : '['))
                        open.pop_back();
                    else
                        result.kinds[i] = Kind::Bad;
                }
                else if (c == '}')
                {
                    while (!open.empty() && result.text[open.back()] != '{')
                    {
                        result.kinds[open.back()] = Kind::Bad;
                        open.pop_back();
                    }

                    if (!open.empty())
                        open.pop_back();
                }
            }

            for (size_t i : open)
                if (result.text[i] != '{')
                    result.kinds[i] = Kind::Bad;
            return result;
        }

        class Cleaner
        {
        public:
            Cleaner(std::string_view css, const std::string& file, int firstLine) : lexed(Lex(css)), file(file), line(firstLine) {}

            std::string Sheet()
            {
                std::string out;
                Rules(Scope::Top, out);
                return out;
            }

            std::string Declarations()
            {
                std::string out;
                while (at < lexed.text.size())
                {
                    Block(out);
                    if (at < lexed.text.size())
                    {
                        Say(line, "a '}' in a style attribute");
                        at++;
                    }
                }

                return out;
            }

        private:
            enum class Scope { Top, Media, Keyframes };

            Lexed lexed;
            const std::string& file;
            int line;
            size_t at = 0;

            bool Is(char c) const { return at < lexed.text.size() && lexed.kinds[at] == Kind::Code && lexed.text[at] == c; }

            void Say(int where, const std::string& what)
            {
                Place place(file, where);
                Warn(what);
            }

            static void Newlines(std::string_view text, std::string& into) { into.append((size_t)std::count(text.begin(), text.end(), '\n'), '\n'); }

            // Takes one character, keeping count of the lines.
            char Next()
            {
                const char c = lexed.text[at++];
                if (c == '\n')
                    line++;
                return c;
            }

            void SkipSpace(std::string& into)
            {
                while (at < lexed.text.size() && (IsSpace(lexed.text[at]) || lexed.text[at] == kComment))
                    if (Next() == '\n')
                        into += '\n';
            }

            // At a '{': past the '}' that belongs to it.
            void SkipBlock(std::string& into)
            {
                int depth = 0;
                while (at < lexed.text.size())
                {
                    const bool opens = Is('{'), closes = Is('}');
                    if (Next() == '\n')
                        into += '\n';
                    depth += opens ? 1 : closes ? -1 : 0;
                    if (depth == 0 && closes)
                        return;
                }
            }

            struct Prelude
            {
                std::string text; // on one line
                int lines = 0;
                char end = 0; // '{', ';', '}' or 0 at the end of the sheet
                bool bad = false;
            };

            // Up to the '{' or ';' that ends it; a '}' too when the rule is inside a block. None of them is taken.
            Prelude ReadPrelude(Scope scope)
            {
                Prelude prelude;
                int depth = 0;
                while (at < lexed.text.size())
                {
                    const Kind kind = lexed.kinds[at];
                    const char c = lexed.text[at];
                    if (kind == Kind::Code)
                    {
                        if (c == '{' || (c == ';' && depth == 0) || (c == '}' && scope != Scope::Top))
                        {
                            prelude.end = c;
                            break;
                        }

                        depth += c == '(' || c == '[' ? 1 : c == ')' || c == ']' ? -1 : 0;
                    }

                    prelude.bad = prelude.bad || kind == Kind::Bad;
                    Next();
                    if (c == '\n')
                        prelude.lines++;
                    if (prelude.text.size() <= kMaxDeclarationBytes)
                        prelude.text += IsSpace(c) ? ' ' : c;
                }

                prelude.bad = prelude.bad || prelude.text.size() > kMaxDeclarationBytes || depth > kMaxParentheses;
                return prelude;
            }

            void Rules(Scope scope, std::string& into)
            {
                for (;;)
                {
                    SkipSpace(into);
                    if (at >= lexed.text.size())
                        return;
                    if (Is('}'))
                    {
                        if (scope != Scope::Top)
                            return;
                        Say(line, "a '}' without a rule");
                        at++;
                        continue;
                    }

                    if (Is('@'))
                    {
                        AtRule(scope, into);
                        continue;
                    }

                    const int first = line;
                    // A ';' on its own is not a part of the next rule's selector.
                    Prelude prelude = ReadPrelude(scope);
                    // In a selector a comment is nothing.
                    prelude.text.erase(std::remove(prelude.text.begin(), prelude.text.end(), kComment), prelude.text.end());
                    prelude.text = std::string(Trim(prelude.text));
                    if (prelude.end != '{')
                    {
                        if (!prelude.text.empty() || prelude.bad)
                            Say(first, "'" + prelude.text.substr(0, 80) + "' is no rule and is left out");
                        into.append((size_t)prelude.lines, '\n');
                        if (prelude.end == ';')
                            at++;
                        continue;
                    }

                    if (prelude.bad || prelude.text.empty())
                    {
                        Say(first, "a rule with a damaged selector is left out");
                        into.append((size_t)prelude.lines, '\n');
                        SkipBlock(into);
                        continue;
                    }

                    into += prelude.text;
                    into.append((size_t)prelude.lines, '\n');
                    Braced(into);
                }
            }

            // At the '{' of a block of declarations.
            void Braced(std::string& into)
            {
                at++;
                into += kOpen;
                Block(into);
                if (Is('}'))
                    at++;
                into += kClose;
            }

            // Declarations up to the '}' of their block.
            void Block(std::string& into)
            {
                std::string declaration;
                bool bad = false, blank = true;
                int depth = 0, first = line;
                auto submit = [&] {
                    if (bad || declaration.size() > kMaxDeclarationBytes)
                    {
                        Say(first, "a damaged declaration is left out: '" + std::string(Trim(declaration).substr(0, 80)) + "'");
                        Newlines(declaration, into);
                    }
                    else if (!blank)
                    {
                        into += declaration;
                        into += kEnd;
                    }
                    else
                        Newlines(declaration, into);
                    declaration.clear();
                    bad = false;
                    blank = true;
                    depth = 0;
                };

                while (at < lexed.text.size())
                {
                    const Kind kind = lexed.kinds[at];
                    const char c = lexed.text[at];
                    if (kind == Kind::Code)
                    {
                        if (c == '}')
                            break;
                        if (c == ';' && depth == 0)
                        {
                            at++;
                            submit();
                            continue;
                        }

                        if (c == '{')
                        {
                            Say(line, "nested rules are not supported");
                            std::string newlines;
                            Newlines(declaration, newlines);
                            SkipBlock(newlines);
                            declaration = newlines;
                            blank = true;
                            submit();
                            continue;
                        }

                        depth += c == '(' || c == '[' ? 1 : c == ')' || c == ']' ? -1 : 0;
                        bad = bad || depth > kMaxParentheses;
                    }

                    bad = bad || kind == Kind::Bad;
                    const bool comment = c == kComment && kind == Kind::Code;
                    if (blank && !IsSpace(c) && !comment)
                    {
                        blank = false;
                        first = line;
                    }

                    Next();
                    if (declaration.size() <= kMaxDeclarationBytes)
                        declaration += comment ? ' ' : c;
                    else if (c == '\n')
                        declaration += c, bad = true;
                    else
                        bad = true;
                }

                submit();
            }

            void AtRule(Scope scope, std::string& into)
            {
                const int first = line;
                at++; // '@'
                Prelude prelude = ReadPrelude(scope);
                std::replace(prelude.text.begin(), prelude.text.end(), kComment, ' ');
                prelude.text = std::string(Trim(prelude.text));
                size_t name = 0;
                while (name < prelude.text.size() && IsName(prelude.text[name]))
                    name++;
                const std::string keyword = Lowered(prelude.text.substr(0, name));
                const std::string rest(Trim(std::string_view(prelude.text).substr(name)));
                const bool vendor = StartsWith(keyword, "-");

                if (prelude.end != '{')
                {
                    if (keyword != "charset" && !vendor)
                        Say(first, "@" + keyword + " is not supported");
                    into.append((size_t)prelude.lines, '\n');
                    if (prelude.end == ';')
                        at++;
                    return;
                }

                const bool media = keyword == "media" && scope == Scope::Top;
                const bool keyframes = keyword == "keyframes" && scope != Scope::Keyframes;
                const bool declarations = (keyword == "font-face" || keyword == "decorator" || keyword == "spritesheet") && scope != Scope::Keyframes;
                if (prelude.bad || (!media && !keyframes && !declarations))
                {
                    if (!vendor)
                        Say(first, "@" + keyword + (prelude.bad ? " is damaged and left out" : " is not supported here: its block is left out"));
                    into.append((size_t)prelude.lines, '\n');
                    SkipBlock(into);
                    return;
                }

                if (media)
                {
                    Media(rest, first, prelude.lines, into);
                    return;
                }

                into += kAt;
                into += keyword;
                if (!rest.empty())
                    into += ' ' + rest;
                into.append((size_t)prelude.lines, '\n');
                if (declarations)
                {
                    Braced(into);
                    return;
                }

                at++;
                into += kOpen;
                Rules(Scope::Keyframes, into);
                if (Is('}'))
                    at++;
                into += kClose;
            }

            // What RmlUi can ask of a query: false when the query never holds. `condition` is empty when it always does.
            bool Query(std::string_view query, std::string& condition, int where)
            {
                const std::vector<std::string> words = Split(Lowered(query), ' ');
                bool negated = false, never = false;
                std::vector<std::string> conditions;
                for (size_t i = 0; i < words.size(); i++)
                {
                    std::string word = words[i];
                    if (word == "only" || word == "and" || word == "screen" || word == "all")
                        continue;
                    if (word == "not" && i == 0)
                        negated = true;
                    else if (word == "print" || word == "speech")
                        never = true;
                    else
                    {
                        if (StartsWith(word, "and("))
                            word.erase(0, 3);
                        if (word.size() < 2 || word.front() != '(' || word.back() != ')')
                        {
                            Say(where, "the media query '" + std::string(query.substr(0, 120)) + "' is not understood: its rules are left out");
                            return false;
                        }

                        const std::string inside = word.substr(1, word.size() - 2);
                        const size_t colon = inside.find(':');
                        const std::string feature(Trim(std::string_view(inside).substr(0, colon)));
                        const std::string value(colon == std::string::npos ? std::string_view() : Trim(std::string_view(inside).substr(colon + 1)));
                        static const std::unordered_set<std::string> kFeatures = {"width", "min-width", "max-width", "height", "min-height", "max-height",
                            "aspect-ratio", "min-aspect-ratio", "max-aspect-ratio", "resolution", "min-resolution", "max-resolution", "orientation", "theme"};
                        if (feature == "prefers-reduced-motion")
                            never = never || value != "no-preference"; // nobody has asked for less motion
                        else if (kFeatures.count(feature) != 0 && !value.empty())
                            conditions.push_back("(" + feature + ": " + value + ")");
                        else
                        {
                            Say(where, "the media feature '" + feature.substr(0, 60) + "' is not supported: its rules are left out");
                            return false;
                        }
                    }
                }

                if (never)
                    return negated; // "not print" always holds
                if (negated && conditions.empty())
                    return false;
                for (const std::string& each : conditions)
                    condition += (condition.empty() ? (negated ? "not " : "") : " and ") + each;
                return true;
            }

            void Media(const std::string& list, int where, int lines, std::string& into)
            {
                std::vector<std::string> conditions;
                for (const std::string& query : Split(list, ','))
                {
                    std::string condition;
                    if (conditions.size() < kMaxQueries && Query(query, condition, where))
                        conditions.push_back(std::move(condition));
                }

                into.append((size_t)lines, '\n');
                at++; // '{'
                std::string inside;
                const int before = line;
                Rules(Scope::Media, inside);
                if (Is('}'))
                    at++;

                if (std::find(conditions.begin(), conditions.end(), std::string()) != conditions.end())
                    conditions = {std::string()};
                if (conditions.empty())
                {
                    into.append((size_t)(line - before), '\n');
                    return;
                }

                for (const std::string& condition : conditions)
                {
                    if (condition.empty())
                    {
                        into += inside;
                        continue;
                    }

                    into += kAt;
                    into += "media " + condition + kOpen + inside + kClose;
                }
            }
        };


        std::string RunCleanerSheet(std::string_view text, const std::string& file, int startLine)
        {
            return Cleaner(text, file, startLine).Sheet();
        }
        std::string RunCleanerDeclarations(std::string_view text, const std::string& file)
        {
            return Cleaner(text, file, 0).Declarations();
        }
} // namespace weft::css::detail
