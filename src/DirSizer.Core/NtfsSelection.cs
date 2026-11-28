// Collect the unified CLI's requested rankings while attributing logical sizes to parents.
// Dedicated readers and index construction keep their existing full candidate sets.
public sealed class NtfsSelection(UnifiedScanOptions options)
{
    readonly PriorityQueue<FileRecord, long> files = new();
    readonly List<FileRecord> children = [];
    long fileCount;
    long directoryCount;

    public void AddFileSizes(Dictionary<ulong, FileRecord> records)
    {
        var filter = options.Filter;
        var paths = filter?.RootState is null ? null : new DirectoryStates(records, filter);
        foreach (var record in records.Values)
        {
            if (record.IsDirectory)
            {
                directoryCount++;
                continue;
            }
            if (filter is not null && (record.DisplayName is null ||
                !filter.Matches(paths?.For(record.Parent.RecordNumber), record.DisplayName))) continue;
            fileCount++;
            if (RecordLookup.TryGetDirectory(records, record.Parent, out var parent))
                parent.Size += record.LogicalSize;
            if (options.Files && record.LogicalSize > 0) Keep(files, record, record.LogicalSize);
            if (options.RootChildren && record.Parent.RecordNumber == 5) children.Add(record);
        }
    }

    public ResultCandidates Finish(Dictionary<ulong, FileRecord> records)
    {
        var directories = new PriorityQueue<FileRecord, long>();
        if (options.Dirs || options.RootChildren)
        {
            foreach (var record in records.Values)
            {
                if (!record.IsDirectory) continue;
                if (options.Dirs) Keep(directories, record, record.Size);
                if (options.RootChildren && record.Parent.RecordNumber == 5) children.Add(record);
            }
            children.Sort((a, b) => ResultSelector.SizeOf(b).CompareTo(ResultSelector.SizeOf(a)));
        }
        return new ResultCandidates(children, Descending(directories), Descending(files), directoryCount, fileCount, Ranked: true);
    }

    void Keep(PriorityQueue<FileRecord, long> queue, FileRecord record, long size)
    {
        if (queue.Count < options.Top) queue.Enqueue(record, size);
        else if (queue.TryPeek(out _, out var min) && size > min) queue.DequeueEnqueue(record, size);
    }

    static List<FileRecord> Descending(PriorityQueue<FileRecord, long> queue)
    {
        var result = new List<FileRecord>(queue.Count);
        while (queue.TryDequeue(out var record, out _)) result.Add(record);
        result.Reverse();
        return result;
    }

    sealed class DirectoryStates(Dictionary<ulong, FileRecord> records, FileFilter filter)
    {
        readonly Dictionary<ulong, int[]?> states = new() { [5] = filter.RootState };
        readonly Stack<FileRecord> chain = new();

        public int[]? For(ulong id)
        {
            int[]? state;
            while (!states.TryGetValue(id, out state))
            {
                // A provisional null also terminates corrupt parent cycles.
                states.Add(id, null);
                if (!records.TryGetValue(id, out var dir) || !dir.IsDirectory || dir.DisplayName is null) break;
                chain.Push(dir);
                id = dir.Parent.RecordNumber;
            }
            while (chain.TryPop(out var dir))
            {
                state = filter.Enter(state, dir.DisplayName!);
                states[dir.Reference.RecordNumber] = state;
            }
            return state;
        }
    }
}
