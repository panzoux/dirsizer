namespace DirSizer.Agent;

internal sealed class DiskSource(string root, bool gitignore) : IEntrySource
{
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
}
