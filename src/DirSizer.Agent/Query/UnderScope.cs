namespace DirSizer.Agent;

// Tracks whether the requested under directory was seen, and how many directories below it were excluded by name.
// It works from entries alone, so a pruned scan, an index build and an index replay give the same answer.
internal sealed class UnderScope(string under)
{
    private bool found = under == ".";
    private bool insideExcluded;

    internal long Excluded { get; private set; }

    // Returns true for an excluded directory, which queries must not treat as a result.
    internal bool Observe(Entry entry)
    {
        if (!entry.IsDirectory) return false;
        if (!entry.Excluded)
        {
            found = found || IsSame(entry.RelativePath, under);
            return false;
        }

        if (FindQuery.IsAtOrUnder(entry.RelativePath, under)) Excluded++;
        else if (IsSame(entry.RelativePath, under) || FindQuery.IsAtOrUnder(under, entry.RelativePath)) insideExcluded = true;
        return true;
    }

    internal string? Notice(int skipped)
    {
        if (found) return null;
        if (insideExcluded) return "under_excluded";
        // After an incomplete scan the directory may exist below a part that could not be read.
        return skipped == 0 ? "under_not_found" : null;
    }

    // True for under itself, its ancestors and its descendants: the only directories a scan has to open.
    internal static bool IsOnPath(string path, string under) =>
        under == "." || IsSame(path, under) || FindQuery.IsAtOrUnder(path, under) || FindQuery.IsAtOrUnder(under, path);

    private static bool IsSame(string path, string under) => string.Equals(path, under, StringComparison.OrdinalIgnoreCase);
}
