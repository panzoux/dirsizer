namespace DirSizer.Agent;

internal sealed class EntryIndex(long budgetBytes) : IEntrySource
{
    private const int BlockCapacity = 256;
    private const long BlockBytes = 64 + 48 * BlockCapacity;

    private readonly List<Entry[]> _blocks = [];

    internal int Count { get; private set; }
    internal long Bytes { get; private set; }

    // Null when the change journal cannot tell whether this index is still current.
    internal DirectoryTable? Directories { get; set; }

    internal Entry this[int position] => _blocks[position / BlockCapacity][position % BlockCapacity];

    internal bool TryAdd(Entry entry)
    {
        bool needsBlock = Count == _blocks.Count * BlockCapacity;
        if (!TryCharge(StringBytes(entry.RelativePath) + (needsBlock ? BlockBytes : 0)))
            return false;

        if (needsBlock)
            _blocks.Add(new Entry[BlockCapacity]);
        _blocks[^1][Count++ % BlockCapacity] = entry;
        return true;
    }

    internal bool TryCharge(long bytes)
    {
        if (bytes > budgetBytes - Bytes)
            return false;
        Bytes += bytes;
        return true;
    }

    internal static long StringBytes(string text) => (32 + 2L * text.Length + 7) & ~7L;

    public ScanReport Visit(Action<Entry> accept, CancellationToken stop, string under = ".")
    {
        for (int i = 0; i < Count; i++)
        {
            stop.ThrowIfCancellationRequested();
            accept(this[i]);
        }
        stop.ThrowIfCancellationRequested();
        return default;
    }
}
