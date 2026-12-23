namespace DirSizer.Agent;

// Excluded marks a directory skipped by name, or a file or directory skipped by .gitignore. It is reported once,
// is never a result, and a directory's contents are never read.
internal readonly record struct Entry(string RelativePath, bool IsDirectory, long Bytes, bool Excluded = false);
internal readonly record struct ScanReport(int Skipped, string? Error);

internal interface IEntrySource
{
    // A source may use under to avoid reading unrelated directories. It may also emit entries outside under,
    // so queries always filter. Pass "." to visit everything, as index construction requires.
    ScanReport Visit(Action<Entry> accept, CancellationToken stop, string under = ".");
}

// A source that can tell which part of an earlier index is out of date.
internal interface IIndexSource : IEntrySource
{
    // False when changes cannot be followed here; use Visit instead. A null index with a complete report means that it
    // exceeded the budget.
    bool TryBuild(Action<Entry> accept, long budgetBytes, CancellationToken stop, out ScanReport report, out EntryIndex? index);

    // updated is set only for Updated.
    RefreshOutcome Refresh(EntryIndex index, long budgetBytes, CancellationToken stop, out EntryIndex? updated);
}

internal interface IQuery
{
    void Accept(Entry entry);
    Response Finish(ScanReport scan);
}

internal interface IWorker : IDisposable
{
    int Pid { get; }
    WorkerReply Execute(Request request, bool retain, long budgetBytes);
}

internal readonly record struct WorkerReply(Response Result, long IndexBytes, bool Retained);
