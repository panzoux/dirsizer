namespace DirSizer.Agent;

internal enum UsageSort { Allocated, Logical }

internal readonly record struct UsageTotals(
    long Files, long LogicalBytes, long AllocatedBytes, long SharedBytes, long UnknownFiles)
{
    public long SingleLinkBytes => checked(AllocatedBytes - SharedBytes);
}

internal readonly record struct UsageItem(
    string Path, long Files, long LogicalBytes, long AllocatedBytes, long SharedBytes, long UnknownFiles)
{
    public long SingleLinkBytes => checked(AllocatedBytes - SharedBytes);
}

internal sealed record UsageResult(
    UsageSort Sort, UsageItem[] Items, UsageTotals? Totals, long Matched = 0, int Skipped = 0,
    long SkippedReparse = 0, int Code = 0, string? Reason = null)
{
    internal bool Truncated => Matched > Items.Length;

    internal static UsageResult Failure(UsageSort sort, int code, string reason) =>
        new(sort, [], null, Code: code, Reason: reason);
}

internal sealed class UsageAggregator
{
    private const int DefaultSharedFileLimit = 100_000;

    private readonly DirectoryTraversal _traversal;
    private readonly IUsageProbe _probe;
    private readonly UsageSort _sort;
    private readonly int _limit;
    private readonly int _sharedFileLimit;
    private readonly PriorityQueue<UsageItem, UsageItem> _largest;
    private readonly Dictionary<UsageFileId, SharedFile> _sharedFiles = [];

    private Counters _current;
    private Counters _totals;
    private long _completedGroups;
    private bool _sawChangedType;

    private UsageAggregator(DirectoryTraversal traversal, IUsageProbe probe, UsageSort sort, int limit, int sharedFileLimit)
    {
        _traversal = traversal;
        _probe = probe;
        _sort = sort;
        _limit = limit;
        _sharedFileLimit = sharedFileLimit;
        _largest = new PriorityQueue<UsageItem, UsageItem>(limit, new WorstFirst(sort));
    }

    internal static UsageResult Scan(string root, UsageSort sort, int limit, CancellationToken stop = default)
    {
        stop.ThrowIfCancellationRequested();
        string? error = RootValidation.Validate(root, out RootPath validated);
        if (error is not null)
            return UsageResult.Failure(sort, error == "invalid_request" ? 2 : 1, error);

        try
        {
            string format = new DriveInfo(validated.Display[..3]).DriveFormat;
            if (!format.Equals("NTFS", StringComparison.OrdinalIgnoreCase))
                return UsageResult.Failure(sort, 1, "unsupported_volume");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return UsageResult.Failure(sort, 1, "root_unreadable");
        }

        return Scan(validated, sort, limit, new FindFirstFactory().Create(), new NtfsUsageProbe(), stop: stop);
    }

    internal static UsageResult Scan(RootPath root, UsageSort sort, int limit, IDirectoryEnumerator enumerator,
        IUsageProbe probe, int sharedFileLimit = DefaultSharedFileLimit, CancellationToken stop = default)
    {
        var traversal = new DirectoryTraversal(root, enumerator, excludeDirectoryNames: false, stop);
        var aggregator = new UsageAggregator(traversal, probe, sort, limit, sharedFileLimit);
        try
        {
            return aggregator.Run();
        }
        catch (OverflowException)
        {
            return UsageResult.Failure(sort, 1, "overflow");
        }
    }

    private UsageResult Run()
    {
        // Finish the root-files group in a single read. Keep only the paths of directories awaiting their turn.
        var directories = new List<string>();
        ReadResult root = _traversal.ReadDirectory("", depth: 0, entry =>
        {
            if (entry.IsDirectory)
                directories.Add(entry.RelativePath);
            else
                AcceptFile(entry);
        });
        if (root.Outcome != ReadOutcome.Complete)
            return UsageResult.Failure(_sort, 1, "root_unreadable");

        if (_current.Files != 0)
            CompleteGroup(".");

        Action<Entry> accept = AcceptFile;
        foreach (string directory in directories)
        {
            _traversal.VisitTree(directory, depth: 1, accept);
            CompleteGroup(directory);
        }

        var items = new UsageItem[_largest.Count];
        for (int i = items.Length - 1; i >= 0; i--)
            items[i] = _largest.Dequeue();

        bool partial = _totals.UnknownFiles != 0 || _traversal.Skipped != 0 || _sawChangedType;
        return new UsageResult(_sort, items, _totals.ToTotals(), _completedGroups, _traversal.Skipped,
            _traversal.SkippedReparse, partial ? 3 : 0, partial ? "partial" : null);
    }

    private void CompleteGroup(string path)
    {
        var item = new UsageItem(path, _current.Files, _current.LogicalBytes, _current.AllocatedBytes,
            _current.SharedBytes, _current.UnknownFiles);
        if (_largest.Count < _limit)
            _largest.Enqueue(item, item);
        else
            _largest.EnqueueDequeue(item, item);

        _completedGroups = checked(_completedGroups + 1);
        _current = default;
    }

    private void AcceptFile(Entry entry)
    {
        if (entry.IsDirectory)
            return;

        UsageProbeResult file = _probe.Read(_traversal.GetExtendedPath(entry.RelativePath));
        if (file.Status == UsageProbeStatus.ChangedType)
        {
            _sawChangedType = true;
            return;
        }

        long logical = file.LogicalBytes is long length && length >= 0 ? length : entry.Bytes;
        if (logical < 0)
            throw new OverflowException("Enumerated logical length exceeds Int64.");

        _current.CountFile(logical);
        _totals.CountFile(logical);
        if (file.Status == UsageProbeStatus.Success && file.AllocatedBytes is long allocated && allocated >= 0
            && file.LinkCount is uint links && links != 0 && CountAllocation(file.FileId, logical, allocated, links))
            return;

        _current.UnknownFiles = checked(_current.UnknownFiles + 1);
        _totals.UnknownFiles = checked(_totals.UnknownFiles + 1);
    }

    private bool CountAllocation(UsageFileId? fileId, long logical, long allocated, uint links)
    {
        if (links == 1)
        {
            _current.CountAllocation(allocated, shared: false);
            _totals.CountAllocation(allocated, shared: false);
            return true;
        }

        if (fileId is not UsageFileId id)
            return false;

        if (_sharedFiles.TryGetValue(id, out SharedFile previous))
        {
            if (previous.LogicalBytes != logical || previous.AllocatedBytes != allocated || previous.LinkCount != links)
                return false;

            if (previous.LastGroup != _completedGroups)
            {
                _current.CountAllocation(allocated, shared: true);
                _sharedFiles[id] = previous with { LastGroup = _completedGroups };
            }
            return true;
        }

        if (_sharedFiles.Count >= _sharedFileLimit)
            return false;

        _sharedFiles.Add(id, new SharedFile(logical, allocated, links, _completedGroups));
        _current.CountAllocation(allocated, shared: true);
        _totals.CountAllocation(allocated, shared: true);
        return true;
    }

    private struct Counters
    {
        internal long Files;
        internal long LogicalBytes;
        internal long AllocatedBytes;
        internal long SharedBytes;
        internal long UnknownFiles;

        internal void CountFile(long logical)
        {
            checked
            {
                Files += 1;
                LogicalBytes += logical;
            }
        }

        internal void CountAllocation(long allocated, bool shared)
        {
            checked
            {
                AllocatedBytes += allocated;
                if (shared)
                    SharedBytes += allocated;
            }
        }

        internal readonly UsageTotals ToTotals() => new(Files, LogicalBytes, AllocatedBytes, SharedBytes, UnknownFiles);
    }

    private readonly record struct SharedFile(long LogicalBytes, long AllocatedBytes, uint LinkCount, long LastGroup);

    // PriorityQueue removes its smallest element first. Give the least desirable row the smallest priority.
    private sealed class WorstFirst(UsageSort sort) : IComparer<UsageItem>
    {
        public int Compare(UsageItem left, UsageItem right)
        {
            int bytes = sort == UsageSort.Logical
                ? left.LogicalBytes.CompareTo(right.LogicalBytes)
                : left.AllocatedBytes.CompareTo(right.AllocatedBytes);
            if (bytes != 0) return bytes;

            int path = StringComparer.OrdinalIgnoreCase.Compare(right.Path, left.Path);
            return path != 0 ? path : StringComparer.Ordinal.Compare(right.Path, left.Path);
        }
    }
}
