namespace DirSizer.Agent;

internal sealed class DiskSource(string root, bool gitignore) : IIndexSource
{
    private IndexedTree? _tree;

    public ScanReport Visit(Action<Entry> accept, CancellationToken stop, string under = ".")
    {
        stop.ThrowIfCancellationRequested();
        string? error = RootValidation.Validate(root, out RootPath validated);
        if (error is not null)
            return new ScanReport(0, error);

        var traversal = new DirectoryTraversal(validated, new FindFirstFactory().Create(),
            excludeDirectoryNames: true, stop,
            gitignore ? IgnoreFiles.Read : null,
            gitignore ? IgnoreFiles.FindOuterRules(validated.Extended, IgnoreFiles.IsRepository, IgnoreFiles.Read) : null);
        return traversal.VisitTree("", depth: 0, accept, under);
    }

    public bool TryBuild(Action<Entry> accept, long budgetBytes, CancellationToken stop, out ScanReport report,
        out EntryIndex? index)
    {
        report = default;
        index = null;
        _tree = null;
        // An invalid root is reported by the ordinary scan.
        if (RootValidation.Validate(root, out RootPath validated) is not null || !IsNtfs(validated))
            return false;

        _tree = new IndexedTree(validated, new TreeAccess(new IdentifyingEnumerator(),
            new UsnChangeJournal(@"\\.\" + validated.Display[..2]), IdentifyingEnumerator.Identify,
            gitignore ? IgnoreFiles.Read : null, IgnoreFiles.IsRepository,
            () => RootValidation.Validate(root, out _) is null));
        return _tree.TryBuild(accept, budgetBytes, stop, out report, out index);
    }

    public RefreshOutcome Refresh(EntryIndex index, long budgetBytes, CancellationToken stop, out EntryIndex? updated)
    {
        updated = null;
        return _tree?.Refresh(index, budgetBytes, stop, out updated) ?? RefreshOutcome.Unverified;
    }

    private static bool IsNtfs(RootPath path)
    {
        try
        {
            return new DriveInfo(path.Display[..3]).DriveFormat.Equals("NTFS", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
