namespace DirSizer.Agent;

// One instance per worker, with requests executed sequentially.
internal sealed class WorkerEngine(IEntrySource source)
{
    private EntryIndex? _index;

    internal WorkerReply Execute(Request request, bool retain, long budgetBytes, CancellationToken stop)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(budgetBytes);
        stop.ThrowIfCancellationRequested();
        IQuery query = QueryFactory.Create(request);
        if (retain && !request.Fresh && _index is { } cached && cached.Bytes <= budgetBytes)
        {
            ScanReport replayed = cached.Visit(query.Accept, stop);
            Response replay = query.Finish(replayed);
            stop.ThrowIfCancellationRequested();
            if (replay.Code == 0)
                return new WorkerReply(replay with { Source = "hit" }, cached.Bytes, Retained: true);

            _index = null;
            return new WorkerReply(replay, 0, Retained: false);
        }

        _index = null;
        EntryIndex? candidate = retain ? new EntryIndex(budgetBytes) : null;
        bool exceededBudget = false;
        ScanReport scan = source.Visit(entry =>
        {
            stop.ThrowIfCancellationRequested();
            query.Accept(entry);
            if (candidate is not null && !candidate.TryAdd(entry))
            {
                candidate = null;
                exceededBudget = true;
            }
        }, stop, retain ? "." : request.Under);
        Response result = query.Finish(scan);
        stop.ThrowIfCancellationRequested();

        if (result.Code == 0 && candidate is not null)
        {
            _index = candidate;
            return new WorkerReply(result with { Source = "build" }, candidate.Bytes, Retained: true);
        }

        if (result.Code == 0 && exceededBudget)
            result = result with { Reason = "budget" };
        return new WorkerReply(result, 0, Retained: false);
    }
}
