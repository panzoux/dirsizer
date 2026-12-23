using System.Text;

namespace DirSizer.Agent;

internal enum RefreshOutcome { Unverified, Current, Updated, Rebuild }

// What IndexedTree needs from the disk, so tests can supply a tree in memory.
internal sealed record TreeAccess(
    IIdentifyingEnumerator Enumerator, IChangeJournal Journal, Func<string, ulong?> Identify,
    Func<string, string?>? ReadIgnoreFile, Func<string, bool> IsRepository, Func<bool> IsRootValid);

// Builds an index that remembers its directories, and brings it up to date by listing only the changed ones. The
// journal is always read before the disk, so a change made meanwhile is seen again next time. Whenever the changes
// cannot be followed with certainty the answer is Rebuild.
internal sealed class IndexedTree(RootPath root, TreeAccess access)
{
    private sealed record Changes(HashSet<ulong> Listed, HashSet<ulong> Moved);

    // False when the volume has no usable journal. A null index with a complete report means it exceeded the budget.
    internal bool TryBuild(Action<Entry> accept, long budgetBytes, CancellationToken stop, out ScanReport report,
        out EntryIndex? index)
    {
        report = default;
        index = null;
        if (access.Journal.Mark() is not JournalMark mark || FindAncestors() is not HashSet<ulong> ancestors)
            return false;

        IgnoreRules? outerRules = FindOuterRules(out string signature);
        report = Scan(accept, budgetBytes, new DirectoryTable(mark, ancestors, outerRules, signature), null, null, stop, out index);
        return true;
    }

    internal RefreshOutcome Refresh(EntryIndex index, long budgetBytes, CancellationToken stop, out EntryIndex? updated)
    {
        updated = null;
        if (index.Directories is not DirectoryTable table)
            return RefreshOutcome.Unverified;

        var changes = new Changes([], []);
        bool outsideChanged = false;
        if (!access.Journal.TryRead(table.Mark, (id, parent) =>
            {
                if (table.Contains(parent)) changes.Listed.Add(parent);
                if (table.Contains(id)) changes.Moved.Add(id);
                if (table.Ancestors.Contains(id) || table.Ancestors.Contains(parent)) outsideChanged = true;
            }, out JournalMark mark))
            return RefreshOutcome.Rebuild;

        stop.ThrowIfCancellationRequested();
        if (outsideChanged && !IsSurroundingsUnchanged(table))
            return RefreshOutcome.Rebuild;
        if (changes.Moved.Contains(table.Root.Id))
            return RefreshOutcome.Rebuild;
        if (changes.Listed.Count == 0 && changes.Moved.Count == 0)
        {
            table.Mark = mark;
            return RefreshOutcome.Current;
        }

        var next = new DirectoryTable(mark, table.Ancestors, table.OuterRules, table.OuterSignature);
        ScanReport report = Scan(static _ => { }, budgetBytes, next, index, changes, stop, out updated);
        // Rules above the root apply only while the root is not a repository itself.
        if (report != default || updated is null || next.Root.IsRepository != table.Root.IsRepository)
        {
            updated = null;
            return RefreshOutcome.Rebuild;
        }
        return RefreshOutcome.Updated;
    }

    private bool IsSurroundingsUnchanged(DirectoryTable table)
    {
        if (!access.IsRootValid() || access.Identify(root.Extended) != table.Root.Id)
            return false;
        _ = FindOuterRules(out string signature);
        return signature == table.OuterSignature;
    }

    private IgnoreRules? FindOuterRules(out string signature)
    {
        var text = new StringBuilder();
        IgnoreRules? rules = access.ReadIgnoreFile is null
            ? null
            : IgnoreFiles.FindOuterRules(root.Extended, access.IsRepository, access.ReadIgnoreFile, text);
        signature = text.ToString();
        return rules;
    }

    private HashSet<ulong>? FindAncestors()
    {
        var ancestors = new HashSet<ulong>();
        for (string? path = IgnoreFiles.Parent(root.Extended); path is not null; path = IgnoreFiles.Parent(path))
        {
            if (access.Identify(path) is not ulong id) return null;
            ancestors.Add(id);
        }
        return ancestors;
    }

    private ScanReport Scan(Action<Entry> accept, long budgetBytes, DirectoryTable table, EntryIndex? previous,
        Changes? changes, CancellationToken stop, out EntryIndex? index)
    {
        var traversal = new DirectoryTraversal(root, access.Enumerator, excludeDirectoryNames: true, stop,
            access.ReadIgnoreFile, table.OuterRules);
        index = new EntryIndex(budgetBytes) { Directories = table };
        var entries = new List<Entry>();
        // Replaced: this path may now name another directory, so nothing remembered below it can be used.
        var pending = new Stack<(string Path, int Depth, IgnoreRules? Rules, bool Replaced)>();
        pending.Push(("", 0, table.OuterRules, previous is null));
        while (pending.TryPop(out var directory))
        {
            stop.ThrowIfCancellationRequested();
            entries.Clear();
            DirectoryRecord? known = directory.Replaced ? null : previous!.Directories!.Find(directory.Path);
            bool replaced = known is null || changes!.Moved.Contains(known.Id);
            DirectoryRecord record;
            if (!replaced && !changes!.Listed.Contains(known!.Id) && ReferenceEquals(known.Inherited, directory.Rules))
            {
                for (int i = 0; i < known.Count; i++)
                    entries.Add(previous![known.Start + i]);
                record = known;
            }
            else
            {
                Listing listing = traversal.ListDirectory(directory.Path, directory.Depth, directory.Rules, entries, known);
                bool complete = listing.Result.Outcome == ReadOutcome.Complete;
                if (!complete && directory.Depth == 0)
                {
                    index = null;
                    return new ScanReport(0, "root_unreadable");
                }
                // An incomplete listing makes the scan partial, and a partial index is never kept.
                ulong id = complete ? access.Enumerator.DirectoryId : 0;
                replaced |= known?.Id != id;
                record = new DirectoryRecord(directory.Path, id, directory.Rules, listing.Rules, listing.IgnoreText,
                    listing.IsRepository, 0, 0);
            }

            if (index is not null)
            {
                record = record with { Start = index.Count, Count = entries.Count };
                if (index.TryCharge(record.Bytes)) table.Add(record);
                else index = null;
            }
            foreach (Entry entry in entries)
            {
                stop.ThrowIfCancellationRequested();
                accept(entry);
                if (index is not null && !index.TryAdd(entry)) index = null;
                if (entry.IsDirectory && !entry.Excluded)
                    pending.Push((entry.RelativePath, directory.Depth + 1, record.Rules, replaced));
            }
        }
        if (traversal.Skipped != 0) index = null;
        return new ScanReport(traversal.Skipped, null);
    }
}
