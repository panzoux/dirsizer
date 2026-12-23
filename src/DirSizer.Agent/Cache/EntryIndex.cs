namespace DirSizer.Agent;

internal sealed class EntryIndex(long budgetBytes) : IEntrySource
{
    private const int BlockCapacity = 256;
    private const long BlockBytes = 64 + 48 * BlockCapacity;

    private sealed class Block
    {
        internal readonly Entry[] Entries = new Entry[BlockCapacity];
        internal int Used;
        internal Block? Next;
    }

    private Block? _first;
    private Block? _last;

    internal long Bytes { get; private set; }

    internal bool TryAdd(Entry entry)
    {
        Block? block = _last;
        bool needsBlock = block is null || block.Used == BlockCapacity;
        long stringBytes = (32 + 2L * entry.RelativePath.Length + 7) & ~7L;
        long addedBytes = stringBytes + (needsBlock ? BlockBytes : 0);
        if (addedBytes > budgetBytes - Bytes)
            return false;

        if (needsBlock)
        {
            block = new Block();
            if (_last is null)
                _first = block;
            else
                _last.Next = block;
            _last = block;
        }

        var target = block!;
        target.Entries[target.Used++] = entry;
        Bytes += addedBytes;
        return true;
    }

    public ScanReport Visit(Action<Entry> accept, CancellationToken stop, string under = ".")
    {
        for (Block? block = _first; block is not null; block = block.Next)
        {
            for (int i = 0; i < block.Used; i++)
            {
                stop.ThrowIfCancellationRequested();
                accept(block.Entries[i]);
            }
        }
        stop.ThrowIfCancellationRequested();
        return default;
    }
}
