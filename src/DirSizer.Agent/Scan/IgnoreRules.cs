namespace DirSizer.Agent;

// The .gitignore lines that apply in one directory, linked to those of the directories above it. Immutable, so
// sibling directories share it. Matching ignores case, as Git does on Windows. Wildcards backtrack only to the
// latest star, so a hostile pattern cannot make the scan exponential.
internal sealed class IgnoreRules
{
    private readonly record struct Rule(string[] Segments, bool Negated, bool DirectoryOnly, bool Anchored);

    // Inside a repository, before any .gitignore. Outside a repository there is no instance and nothing is ignored.
    internal static readonly IgnoreRules Repository = new(null, [], "", "");

    private readonly IgnoreRules? _above;
    private readonly Rule[] _rules;
    private readonly string _baseDirectory;
    private readonly string _prefix;

    private IgnoreRules(IgnoreRules? above, Rule[] rules, string baseDirectory, string prefix)
    {
        _above = above;
        _rules = rules;
        _baseDirectory = baseDirectory;
        _prefix = prefix;
    }

    // baseDirectory is the file's directory relative to the scan root. For a file above the scan root, prefix is the
    // path from the file's directory down to the scan root instead.
    internal IgnoreRules Add(string text, string baseDirectory = "", string prefix = "")
    {
        var rules = new List<Rule>();
        foreach (string line in text.Split('\n'))
            if (TryParse(line, out Rule rule))
                rules.Add(rule);
        return rules.Count == 0 ? this : new IgnoreRules(this, rules.ToArray(), baseDirectory, prefix);
    }

    // The deepest file decides first, and within a file the last matching line. Ignored directories are not opened,
    // so a caller never asks about paths below one.
    internal bool IsIgnored(string path, bool isDirectory)
    {
        ReadOnlySpan<char> name = path.AsSpan(path.LastIndexOf('/') + 1);
        for (IgnoreRules? level = this; level is not null; level = level._above)
        {
            string? fromFile = null;
            for (int i = level._rules.Length - 1; i >= 0; i--)
            {
                ref readonly Rule rule = ref level._rules[i];
                if (rule.DirectoryOnly && !isDirectory) continue;
                bool matches = rule.Anchored
                    ? MatchPath(rule.Segments, fromFile ??= level.Relative(path))
                    : MatchSegment(rule.Segments[0], name);
                if (matches) return !rule.Negated;
            }
        }
        return false;
    }

    private string Relative(string path) =>
        _prefix.Length != 0 ? string.Concat(_prefix, "/", path)
        : _baseDirectory.Length != 0 ? path[(_baseDirectory.Length + 1)..]
        : path;

    private static bool TryParse(string line, out Rule rule)
    {
        rule = default;
        if (line.EndsWith('\r')) line = line[..^1];
        int end = line.Length;
        while (end > 0 && line[end - 1] == ' ' && !IsEscaped(line, end - 1)) end--;
        line = line[..end];
        if (line.Length == 0 || line[0] == '#') return false;

        bool negated = line[0] == '!';
        if (negated) line = line[1..];
        bool directoryOnly = line.EndsWith('/');
        if (directoryOnly) line = line[..^1];
        bool anchored = line.Contains('/');
        if (line.StartsWith('/')) line = line[1..];
        // POSIX classes such as [[:space:]] are not supported. Dropping the line shows more files, never fewer.
        if (line.Length == 0 || line.Contains("[:", StringComparison.Ordinal)) return false;
        rule = new Rule(line.Split('/'), negated, directoryOnly, anchored);
        return true;
    }

    private static bool IsEscaped(string line, int index)
    {
        int backslashes = 0;
        while (index > backslashes && line[index - backslashes - 1] == '\\') backslashes++;
        return backslashes % 2 == 1;
    }

    private static bool MatchPath(string[] pattern, ReadOnlySpan<char> path)
    {
        int p = 0;
        int start = 0;
        int starPattern = -1;
        int starStart = 0;
        // start is the first character of the next path component, and passes the length once all are consumed.
        while (start <= path.Length)
        {
            if (p < pattern.Length && pattern[p] == "**")
            {
                if (p == pattern.Length - 1) return true;
                starPattern = p++;
                starStart = start;
                continue;
            }

            int end = NextSeparator(path, start);
            if (p < pattern.Length && MatchSegment(pattern[p], path[start..end]))
            {
                p++;
                start = end + 1;
                continue;
            }

            if (starPattern < 0) return false;
            starStart = NextSeparator(path, starStart) + 1;
            start = starStart;
            p = starPattern + 1;
        }
        return p == pattern.Length;
    }

    private static int NextSeparator(ReadOnlySpan<char> path, int start)
    {
        int length = path[start..].IndexOf('/');
        return length < 0 ? path.Length : start + length;
    }

    private static bool MatchSegment(ReadOnlySpan<char> pattern, ReadOnlySpan<char> text)
    {
        int p = 0;
        int t = 0;
        int starPattern = -1;
        int starText = 0;
        while (t < text.Length)
        {
            if (p < pattern.Length && pattern[p] == '*')
            {
                starPattern = ++p;
                starText = t;
                continue;
            }
            if (p < pattern.Length && MatchOne(pattern, ref p, text[t]))
            {
                t++;
                continue;
            }
            if (starPattern < 0) return false;
            p = starPattern;
            t = ++starText;
        }
        while (p < pattern.Length && pattern[p] == '*') p++;
        return p == pattern.Length;
    }

    // Consumes one pattern element. p is only meaningful when the result is true.
    private static bool MatchOne(ReadOnlySpan<char> pattern, ref int p, char value)
    {
        char c = pattern[p++];
        if (c == '?') return true;
        if (c == '[') return MatchClass(pattern, ref p, value);
        if (c == '\\')
        {
            if (p == pattern.Length) return false;
            c = pattern[p++];
        }
        return char.ToUpperInvariant(c) == char.ToUpperInvariant(value);
    }

    private static bool MatchClass(ReadOnlySpan<char> pattern, ref int p, char value)
    {
        bool negated = p < pattern.Length && pattern[p] is '!' or '^';
        if (negated) p++;
        char upper = char.ToUpperInvariant(value);
        char lower = char.ToLowerInvariant(value);
        bool found = false;
        for (bool first = true; p < pattern.Length; first = false)
        {
            if (pattern[p] == ']' && !first)
            {
                p++;
                return found != negated;
            }
            if (!TryReadLiteral(pattern, ref p, out char from)) return false;
            char to = from;
            if (p + 1 < pattern.Length && pattern[p] == '-' && pattern[p + 1] != ']')
            {
                p++;
                if (!TryReadLiteral(pattern, ref p, out to)) return false;
            }
            found |= (upper >= from && upper <= to) || (lower >= from && lower <= to);
        }
        return false;
    }

    private static bool TryReadLiteral(ReadOnlySpan<char> pattern, ref int p, out char value)
    {
        value = pattern[p++];
        if (value != '\\') return true;
        if (p == pattern.Length) return false;
        value = pattern[p++];
        return true;
    }
}
