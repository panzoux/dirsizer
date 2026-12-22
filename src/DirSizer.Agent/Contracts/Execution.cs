namespace DirSizer.Agent;

internal readonly record struct Entry(string RelativePath, bool IsDirectory, long Bytes);
internal readonly record struct ScanReport(int Skipped, string? Error);

internal interface IEntrySource
{
    ScanReport Visit(Action<Entry> accept, CancellationToken stop);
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
