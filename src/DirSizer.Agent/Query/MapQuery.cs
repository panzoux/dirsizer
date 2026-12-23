namespace DirSizer.Agent;

internal sealed class MapQuery : IQuery
{
    private sealed class Row(string path)
    {
        internal string Path { get; } = path;
        internal long Files;
        internal long Bytes;
    }

    private readonly string under;
    private readonly int depth;
    private readonly BoundedItems candidates;
    private readonly Dictionary<string, Row> rows = new(StringComparer.Ordinal);
    private long matched;
    private readonly UnderScope scope;
    private bool overflow;

    internal MapQuery(Request request)
    {
        under = request.Under;
        scope = new UnderScope(under);
        depth = request.Depth;
        candidates = new BoundedItems(request.Limit);
    }

    public void Accept(Entry entry)
    {
        if (scope.Observe(entry)) return;
        string path = FindQuery.Normalize(entry.RelativePath);
        if (entry.IsDirectory)
        {
            if (!TryGetDepth(path, out int level) || level < 1 || level > depth) return;
            if (matched == long.MaxValue) { overflow = true; return; }
            matched++;
            bool accepted = candidates.Add(new ResponseItem(path, 0), out ResponseItem? evicted);
            if (evicted is not null) rows.Remove(evicted.Path);
            if (accepted) rows.Add(path, new Row(path));
            return;
        }

        int separator = path.LastIndexOf('/');
        if (separator <= 0) return;
        string parent = path[..separator];
        if (!rows.TryGetValue(parent, out Row? row)) return;
        if (row.Files == long.MaxValue) { overflow = true; return; }
        row.Files++;
        if (entry.Bytes > 0 && row.Bytes > long.MaxValue - entry.Bytes) { overflow = true; return; }
        row.Bytes += entry.Bytes;
    }

    public Response Finish(ScanReport scan)
    {
        if (scan.Error is not null)
            return Response.Failure(scan.Error == "invalid_request" ? 2 : 1, scan.Error);
        if (overflow) return Response.Failure(1, "worker_error");

        ResponseItem[] keys = candidates.Sorted();
        ResponseItem[] items = new ResponseItem[keys.Length];
        for (int i = 0; i < keys.Length; i++)
        {
            Row row = rows[keys[i].Path];
            items[i] = new ResponseItem(row.Path, row.Bytes, row.Files);
        }
        Response response = new()
        {
            Items = items,
            Matched = matched,
            Truncated = matched > items.Length,
            Skipped = scan.Skipped,
            Excluded = scope.Excluded,
            Notice = scope.Notice(scan.Skipped),
            Code = scan.Skipped == 0 ? 0 : 3,
            Reason = scan.Skipped == 0 ? null : "partial"
        };
        return response;
    }

    private bool TryGetDepth(string path, out int level)
    {
        level = 0;
        if (under == ".")
        {
            level = 1;
            for (int i = 0; i < path.Length; i++) if (path[i] == '/') level++;
            return true;
        }
        if (!FindQuery.IsAtOrUnder(path, under)) return false;
        int start = under.Length + 1;
        level = 1;
        for (int i = start; i < path.Length; i++) if (path[i] == '/') level++;
        return true;
    }

}
