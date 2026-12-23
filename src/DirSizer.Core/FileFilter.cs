using System.IO.Enumeration;

// A state contains the path-pattern positions reachable after consuming a directory.
// Siblings reuse it. Matching a file never builds a path or allocates another state.
public sealed class FileFilter
{
    readonly string? namePattern;
    readonly string[]? parts;
    public int[]? RootState { get; }

    public FileFilter(string? namePattern, string? pathPattern)
    {
        if (namePattern is not null && (namePattern.Length == 0 || namePattern.IndexOfAny(['/', '\\']) >= 0))
            throw new ArgumentException("--filter requires a filename pattern without directory separators.");
        this.namePattern = namePattern;
        if (pathPattern is null) return;
        parts = pathPattern.Replace('\\', '/').Split('/');
        foreach (var part in parts)
            if (part is "" or "." or ".." || part.Contains(':'))
                throw new ArgumentException("--path-filter requires a path pattern relative to the scan root.");
        var positions = new List<int>();
        AddPosition(positions, 0);
        RootState = positions.ToArray();
    }

    void AddPosition(List<int> positions, int index)
    {
        while (index < parts!.Length)
        {
            if (positions.Count == 0 || positions[^1] < index) positions.Add(index);
            if (parts[index++] != "**") break;
        }
    }

    public int[]? Enter(int[]? state, string directory)
    {
        if (state is null || state.Length == 0) return state;
        var next = new List<int>();
        foreach (var index in state)
        {
            if (parts![index] == "**") AddPosition(next, index);
            else if (FileSystemName.MatchesSimpleExpression(parts[index], directory)) AddPosition(next, index + 1);
        }
        return next.ToArray();
    }

    public bool Matches(int[]? state, ReadOnlySpan<char> name)
    {
        if (namePattern is not null && !FileSystemName.MatchesSimpleExpression(namePattern, name)) return false;
        if (parts is null) return true;
        if (state is null) return false;
        // A trailing ** consumes the file; earlier components always consume directories.
        return state.Length != 0 && state[^1] == parts.Length - 1
            && FileSystemName.MatchesSimpleExpression(parts[^1], name);
    }
}
