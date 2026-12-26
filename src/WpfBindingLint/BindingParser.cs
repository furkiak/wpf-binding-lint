namespace WpfBindingLint;

/// <summary>A parsed markup extension such as {Binding Name, Mode=TwoWay}. Values are strings or nested extensions.</summary>
internal sealed class MarkupExtension(string name, int start)
{
    public string Name { get; } = name;

    /// <summary>Offset of the opening brace in the attribute value.</summary>
    public int Start { get; } = start;

    public List<(object Value, int Offset)> Positional { get; } = [];

    public Dictionary<string, (object Value, int Offset)> Named { get; } = new(StringComparer.Ordinal);

    public object? Get(string key) => Named.TryGetValue(key, out var v) ? v.Value : null;

    public string? GetString(string key) => Get(key) as string;

    /// <summary>The extension and every extension nested in its arguments.</summary>
    public IEnumerable<MarkupExtension> SelfAndNested() =>
        Positional.Select(p => p.Value).Concat(Named.Values.Select(v => v.Value)).OfType<MarkupExtension>()
            .SelectMany(m => m.SelfAndNested()).Prepend(this);

    /// <summary>Parses an attribute value; null when it is plain text or not well-formed.</summary>
    public static MarkupExtension? Parse(string text)
    {
        int i = 0;
        SkipSpace(text, ref i);
        if (i >= text.Length || text[i] != '{' || text.AsSpan(i).StartsWith("{}")) return null;
        return ParseExtension(text, ref i);
    }

    private static MarkupExtension? ParseExtension(string s, ref int i)
    {
        int start = i++;
        SkipSpace(s, ref i);
        int nameStart = i;
        while (i < s.Length && !char.IsWhiteSpace(s[i]) && s[i] is not ('}' or ',' or '{')) i++;
        var result = new MarkupExtension(s[nameStart..i], start);

        while (true)
        {
            SkipSpace(s, ref i);
            if (i >= s.Length) return null;
            if (s[i] == '}') { i++; return result; }
            if (s[i] == ',') { i++; continue; }

            int offset = i;
            var value = ParseValue(s, ref i, stopAtEquals: true);
            if (value == null) return null;
            SkipSpace(s, ref i);
            if (value is string key && i < s.Length && s[i] == '=')
            {
                i++;
                SkipSpace(s, ref i);
                offset = i;
                value = ParseValue(s, ref i, stopAtEquals: false);
                if (value == null) return null;
                result.Named[key] = (value, offset);
            }
            else
            {
                result.Positional.Add((value, offset));
            }
        }
    }

    private static object? ParseValue(string s, ref int i, bool stopAtEquals)
    {
        if (i < s.Length && s[i] == '{' && !s.AsSpan(i).StartsWith("{}")) return ParseExtension(s, ref i);
        if (i < s.Length && s[i] is '\'' or '"')
        {
            char quote = s[i++];
            int from = i;
            while (i < s.Length && s[i] != quote) i += s[i] == '\\' ? 2 : 1;
            if (i >= s.Length) return null;
            return s[from..i++];
        }

        // Braces nest in values such as StringFormat={}{0:N2}; commas do not split inside [ ] or ( ).
        int begin = i, braces = 0, brackets = 0;
        for (; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '\\') { i++; continue; }
            if (c == '{') braces++;
            else if (c == '}') { if (braces-- == 0) break; }
            else if (c is '[' or '(') brackets++;
            else if (c is ']' or ')') brackets--;
            else if (braces == 0 && brackets <= 0 && (c == ',' || (stopAtEquals && c == '='))) break;
        }
        return i > s.Length ? null : s[begin..Math.Min(i, s.Length)].TrimEnd();
    }

    private static void SkipSpace(string s, ref int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
    }
}

internal enum StepKind { Property, Indexer, CurrentItem, Attached }

/// <summary>One step of a property path: a name, [index], / (current item) or (Owner.Property).</summary>
internal readonly record struct PathStep(StepKind Kind, string Name, int Offset)
{
    public static List<PathStep> Parse(string path)
    {
        var steps = new List<PathStep>();
        int i = 0;
        while (i < path.Length)
        {
            char c = path[i];
            if (c == '.' || char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '/') { steps.Add(new(StepKind.CurrentItem, "/", i++)); continue; }
            if (c is '[' or '(')
            {
                char close = c == '[' ? ']' : ')';
                int end = path.IndexOf(close, i);
                if (end < 0) end = path.Length - 1;
                steps.Add(new(c == '[' ? StepKind.Indexer : StepKind.Attached, path[i..(end + 1)], i));
                i = end + 1;
                continue;
            }
            int start = i;
            while (i < path.Length && path[i] is not ('.' or '/' or '[' or '(')) i++;
            steps.Add(new(StepKind.Property, path[start..i].Trim(), start));
        }
        return steps;
    }
}
