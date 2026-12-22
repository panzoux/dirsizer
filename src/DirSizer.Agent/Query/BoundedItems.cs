namespace DirSizer.Agent;

internal sealed class BoundedItems
{
    private readonly ResponseItem[] heap;
    internal int Count { get; private set; }

    internal BoundedItems(int capacity) => heap = new ResponseItem[capacity];

    internal bool Add(ResponseItem item, out ResponseItem? evicted)
    {
        evicted = null;
        if (heap.Length == 0) return false;
        if (Count < heap.Length)
        {
            heap[Count] = item;
            SiftUp(Count++);
            return true;
        }
        if (Compare(item, heap[0]) >= 0) return false;
        evicted = heap[0];
        heap[0] = item;
        SiftDown(0);
        return true;
    }

    internal ResponseItem[] Sorted()
    {
        ResponseItem[] result = new ResponseItem[Count];
        Array.Copy(heap, result, Count);
        Array.Sort(result, Compare);
        return result;
    }

    internal static int Compare(ResponseItem? left, ResponseItem? right)
    {
        int ignoreCase = StringComparer.OrdinalIgnoreCase.Compare(left!.Path, right!.Path);
        return ignoreCase != 0 ? ignoreCase : StringComparer.Ordinal.Compare(left.Path, right.Path);
    }

    private void SiftUp(int index)
    {
        while (index > 0)
        {
            int parent = (index - 1) / 2;
            if (Compare(heap[parent], heap[index]) >= 0) return;
            (heap[parent], heap[index]) = (heap[index], heap[parent]);
            index = parent;
        }
    }

    private void SiftDown(int index)
    {
        while (true)
        {
            int left = index * 2 + 1;
            if (left >= Count) return;
            int right = left + 1;
            int larger = right < Count && Compare(heap[right], heap[left]) > 0 ? right : left;
            if (Compare(heap[index], heap[larger]) >= 0) return;
            (heap[index], heap[larger]) = (heap[larger], heap[index]);
            index = larger;
        }
    }
}
