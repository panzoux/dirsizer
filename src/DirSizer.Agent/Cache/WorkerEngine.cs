namespace DirSizer.Agent;

// One instance per worker, with requests executed sequentially.
internal sealed class WorkerEngine(IEntrySource source)
{
    private EntryIndex? _index;

    internal WorkerReply Execute(Request request, bool retain, long budgetBytes, CancellationToken stop)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budgetBytes);
        stop.ThrowIfCancellationRequested();
        if (retain && !request.Fresh && _index is { } cached && cached.Bytes <= budgetBytes
            && Refresh(cached, budgetBytes, stop) is var refreshed && refreshed != RefreshOutcome.Rebuild)
            return Replay(request, refreshed, stop);

        _index = null;
        return retain ? Build(request, budgetBytes, stop) : Scan(request, stop);
    }

    private RefreshOutcome Refresh(EntryIndex cached, long budgetBytes, CancellationToken stop)
    {
        if (source is not IIndexSource tracked) return RefreshOutcome.Unverified;
        // Cancellation or failure part way must not leave an index of unknown age.
        _index = null;
        RefreshOutcome outcome = tracked.Refresh(cached, budgetBytes, stop, out EntryIndex? updated);
        if (outcome != RefreshOutcome.Rebuild) _index = updated ?? cached;
        return outcome;
    }

    private WorkerReply Replay(Request request, RefreshOutcome refreshed, CancellationToken stop)
    {
        EntryIndex index = _index!;
        IQuery query = QueryFactory.Create(request);
        Response replay = query.Finish(index.Visit(query.Accept, stop));
        stop.ThrowIfCancellationRequested();
        if (replay.Code == 0)
            return new WorkerReply(replay with
            {
                Source = refreshed == RefreshOutcome.Updated ? "update" : "hit",
                UpToDate = refreshed != RefreshOutcome.Unverified
            }, index.Bytes, Retained: true);

        _index = null;
        return new WorkerReply(replay, 0, Retained: false);
    }

    private WorkerReply Scan(Request request, CancellationToken stop)
    {
        IQuery query = QueryFactory.Create(request);
        ScanReport scan = source.Visit(entry =>
        {
            stop.ThrowIfCancellationRequested();
            query.Accept(entry);
        }, stop, request.Under);
        Response result = query.Finish(scan);
        stop.ThrowIfCancellationRequested();
        return new WorkerReply(result, 0, Retained: false);
    }

    private WorkerReply Build(Request request, long budgetBytes, CancellationToken stop)
    {
        IQuery query = QueryFactory.Create(request);
        if (source is not IIndexSource tracked
            || !tracked.TryBuild(query.Accept, budgetBytes, stop, out ScanReport scan, out EntryIndex? index))
        {
            var candidate = new EntryIndex(budgetBytes);
            scan = source.Visit(entry =>
            {
                stop.ThrowIfCancellationRequested();
                query.Accept(entry);
                if (candidate is not null && !candidate.TryAdd(entry))
                    candidate = null;
            }, stop);
            index = candidate;
        }

        Response result = query.Finish(scan);
        stop.ThrowIfCancellationRequested();
        if (result.Code == 0 && index is not null)
        {
            _index = index;
            return new WorkerReply(result with { Source = "build" }, index.Bytes, Retained: true);
        }

        if (result.Code == 0)
            result = result with { Reason = "budget" };
        return new WorkerReply(result, 0, Retained: false);
    }
}
