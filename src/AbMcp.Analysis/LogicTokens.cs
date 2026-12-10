using System.Text.RegularExpressions;

namespace AbMcp.Analysis;

internal sealed record LogicToken(string Text, int Line, int Start, int End, bool Name = false);
internal sealed record TagPath(string Base, IReadOnlyList<string> Members, string Text, int Line,
    bool EndsIndexed = false, LogicToken? NameToken = null, string Suffix = "")
{
    public string Key => Base + string.Concat(Members.Select(member => "." + member));
}

internal static class LogicTokens
{
    private static readonly Regex Name = new(
        @"\G(?:[A-Za-z_]\w*:[A-Za-z_0-9]+(?::[A-Za-z_0-9]+)*|[A-Za-z_]\w*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex Number = new(
        @"\G(?:(?:2|8|16)#[0-9A-F_]+|\d[\d_]*(?:\.\d[\d_]*)?(?:E[+-]?\d[\d_]*)?)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static readonly Regex TypedValue = new(
        @"\G(?:[+-]?(?:\d[\d_]*(?:\.\d+)?(?:MS|US|NS|D|H|M|S))+(?![\w])|\d{4}-\d{2}-\d{2}(?:[-T]\d{2}:\d{2}:\d{2}(?:\.\d+)?)?|\d{2}:\d{2}:\d{2}(?:\.\d+)?|[+-]?(?:(?:2|8|16)#[0-9A-F_]+|\d[\d_]*(?:\.\d[\d_]*)?(?:E[+-]?\d[\d_]*)?)|[A-Z_]\w*)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    public static bool IsNameStart(char c) => char.IsAsciiLetter(c) || c == '_';
    public static bool IsNamePart(char c) => IsNameStart(c) || char.IsAsciiDigit(c);

    public static bool SkipString(string text, ref int i)
    {
        var quote = text[i++];
        while (i < text.Length)
        {
            var c = text[i++];
            if (c == '$' && i < text.Length) { i++; continue; }
            if (c != quote) continue;
            if (i == text.Length || text[i] != quote) return true;
            i++;
        }
        return false;
    }

    public static List<LogicToken> Lex(string source, Func<int, int> lineAt, Action<int, string>? syntax = null)
    {
        var tokens = new List<LogicToken>();
        for (var i = 0; i < source.Length;)
        {
            var c = source[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            var start = i;
            if (source.AsSpan(i).StartsWith("//"))
            {
                while (i < source.Length && source[i] is not ('\r' or '\n')) i++;
                continue;
            }
            if (source.AsSpan(i).StartsWith("(*") || source.AsSpan(i).StartsWith("/*"))
            {
                i = SkipComment(source, i);
                if (i < 0)
                {
                    syntax?.Invoke(lineAt(start), "Unclosed comment.");
                    break;
                }
                continue;
            }
            if (c is '\'' or '"')
            {
                // ST strings end at their closing quote. Stop an invalid literal at the next line.
                var newline = source.IndexOf('\n', i);
                if (!SkipString(source, ref i) || (newline >= 0 && i > newline))
                {
                    syntax?.Invoke(lineAt(start), "Unclosed string.");
                    i = newline >= 0 ? newline + 1 : source.Length;
                }
                tokens.Add(new(source[start..i], lineAt(start), start, i));
                continue;
            }
            if (c == '.')
            {
                tokens.Add(new(".", lineAt(i), i, ++i));
                continue;
            }
            var match = IsNameStart(c) ? Name.Match(source, i) : char.IsAsciiDigit(c) ? Number.Match(source, i) : null;
            if (match is { Success: true })
            {
                i += match.Length;
                // Typed literals such as DINT#3, BOOL#TRUE or T#5s are one token.
                if (IsNameStart(c) && i < source.Length && source[i] == '#')
                {
                    i++;
                    var literal = TypedValue.Match(source, i);
                    if (literal.Success) i += literal.Length;
                    tokens.Add(new(source[start..i], lineAt(start), start, i));
                }
                else tokens.Add(new(match.Value, lineAt(start), start, i, IsNameStart(c)));
                continue;
            }
            i += source.AsSpan(i).StartsWith(":=") || source.AsSpan(i).StartsWith("=>") ||
                 source.AsSpan(i).StartsWith("<=") || source.AsSpan(i).StartsWith(">=") ||
                 source.AsSpan(i).StartsWith("<>") ? 2 : 1;
            tokens.Add(new(source[start..i], lineAt(start), start, i));
        }
        return tokens;
    }

    private static int SkipComment(string text, int i)
    {
        var pascal = text[i] == '(';
        var open = pascal ? "(*" : "/*";
        var close = pascal ? "*)" : "*/";
        var depth = 1;
        for (i += 2; i < text.Length - 1; i++)
        {
            if (text.AsSpan(i).StartsWith(open)) { depth++; i++; }
            else if (text.AsSpan(i).StartsWith(close))
            {
                if (--depth == 0) return i + 2;
                i++;
            }
        }
        return -1;
    }

    public static TagPath ReadPath(string source, IReadOnlyList<LogicToken> tokens, ref int i, int end,
        List<(int Start, int End)> indexes)
    {
        var first = tokens[i++];
        var name = first;
        var root = first.Text;
        var members = new List<string>();
        if (root.StartsWith("Program:", StringComparison.OrdinalIgnoreCase) &&
            i + 1 < end && tokens[i].Text == "." && tokens[i + 1].Name)
        {
            name = tokens[i + 1];
            root += "." + name.Text;
            i += 2;
        }

        while (i < end)
        {
            if (tokens[i].Text == "." && i + 1 < end &&
                (tokens[i + 1].Name || tokens[i + 1].Text.All(char.IsAsciiDigit)))
            {
                members.Add(tokens[i + 1].Text);
                i += 2;
                continue;
            }
            if (tokens[i].Text != "[") break;
            var start = ++i;
            var depth = 1;
            while (i < end)
            {
                var value = tokens[i].Text;
                if (value == "[") depth++;
                if (value == "]" && --depth == 0) break;
                i++;
            }
            indexes.Add((start, i));
            if (i < end) i++;
        }
        var last = tokens[i - 1];
        return new(root, members, source[first.Start..last.End], first.Line, last.Text == "]", name,
            source[name.End..last.End]);
    }
}
