using System.IO.Enumeration;

namespace DirSizer.Agent;

internal sealed class FindQuery : IQuery
{
    private readonly string under;
    private readonly int limit;
    private readonly FileFilter filter;
    private readonly BoundedItems matches;
    private long matched;
    private readonly UnderScope scope;
    private bool overflow;

    internal FindQuery(Request request)
    {
        under = request.Under;
        scope = new UnderScope(under);
        limit = request.Limit;
        filter = new FileFilter(request.Name, request.PathFilter);
        matches = new BoundedItems(limit);
    }

    public void Accept(Entry entry)
    {
        if (scope.Observe(entry)) return;
        if (entry.IsDirectory || !IsAtOrUnder(entry.RelativePath, under)) return;
        string path = Normalize(entry.RelativePath);
        int separator = path.LastIndexOf('/');
        ReadOnlySpan<char> name = path.AsSpan(separator + 1);
        if (filter.RootState is null)
        {
            if (!filter.Matches(null, name)) return;
        }
        else
        {
            int[]? state = filter.RootState;
            int slash = 0;
            while (slash < separator)
            {
                int next = path.IndexOf('/', slash);
                if (next < 0 || next > separator) break;
                state = filter.Enter(state, path.AsSpan(slash, next - slash).ToString());
                if (state is null || state.Length == 0) return;
                slash = next + 1;
            }
            if (!filter.Matches(state, name)) return;
        }
        if (matched == long.MaxValue) { overflow = true; return; }
        matched++;
        _ = matches.Add(new ResponseItem(path, entry.Bytes), out _);
    }

    public Response Finish(ScanReport scan)
    {
        if (scan.Error is not null)
            return Response.Failure(scan.Error == "invalid_request" ? 2 : 1, scan.Error);
        if (overflow) return Response.Failure(1, "worker_error");
        Response response = new()
        {
            Code = scan.Skipped == 0 ? 0 : 3,
            Items = matches.Sorted(),
            Matched = matched,
            Truncated = matched > matches.Count,
            Skipped = scan.Skipped,
            Excluded = scope.Excluded,
            Notice = scope.Notice(scan.Skipped),
            Reason = scan.Skipped == 0 ? null : "partial"
        };
        return response;
    }

    internal static bool IsAtOrUnder(string path, string under)
    {
        if (under == ".") return true;
        ReadOnlySpan<char> p = path.AsSpan();
        ReadOnlySpan<char> u = under.AsSpan();
        if (p.Length <= u.Length || !p.StartsWith(u, StringComparison.OrdinalIgnoreCase)) return false;
        return p[u.Length] is '/' or '\\';
    }

    internal static string Normalize(string path) => path.Replace('\\', '/');
}
