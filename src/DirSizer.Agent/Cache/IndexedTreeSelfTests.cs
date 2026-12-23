using System.Buffers.Binary;

namespace DirSizer.Agent;

internal static class IndexedTreeSelfTests
{
    private const long Budget = 64L * 1024 * 1024;
    private static readonly RootPath TestRoot = new(@"C:\outer\work", @"\\?\C:\outer\work");

    internal static void Run()
    {
        CheckTargetedRefresh();
        CheckReplacedDirectory();
        CheckFallbacks();
        CheckEngineSources();
        CheckRandomChanges();
        CheckJournalRecords();
    }

    private static void CheckTargetedRefresh()
    {
        var disk = new FakeDisk();
        Node a = disk.Create(disk.Root, "a", directory: true);
        Node deep = disk.Create(a, "deep", directory: true);
        disk.Create(disk.Create(disk.Root, "b", directory: true), "file", directory: false);
        Node ignored = disk.Create(disk.Root, "bin", directory: true);
        var tree = disk.Open();
        EntryIndex index = Build(tree);

        disk.Reads.Clear();
        Check(Refresh(tree, ref index) == RefreshOutcome.Current && disk.Reads.Count == 0, "no change reads nothing");
        disk.Create(ignored, "output", directory: false);
        disk.Log(999, 998);
        Check(Refresh(tree, ref index) == RefreshOutcome.Current && disk.Reads.Count == 0, "unrelated changes read nothing");
        disk.Create(deep, "new", directory: false);
        Check(Refresh(tree, ref index) == RefreshOutcome.Updated && disk.Reads.Count == 1
            && disk.Reads[0] == TestRoot.Extended + @"\a\deep", "only the changed directory is listed");
        CheckSame(disk, index, "targeted refresh");
        Check(Refresh(tree, ref index) == RefreshOutcome.Current, "a refresh moves the journal position");
        disk.Create(disk.Outer, "noise", directory: false);
        disk.Reads.Clear();
        Check(Refresh(tree, ref index) == RefreshOutcome.Current && disk.Reads.Count == 0, "changes beside the root read nothing");
    }

    private static void CheckReplacedDirectory()
    {
        var disk = new FakeDisk();
        Node a = disk.Create(disk.Root, "a", directory: true);
        disk.Create(disk.Create(a, "same", directory: true), "old", directory: false);
        Node b = disk.Create(disk.Root, "b", directory: true);
        disk.Create(disk.Create(b, "same", directory: true), "new", directory: false);
        var tree = disk.Open();
        EntryIndex index = Build(tree);
        disk.Move(a, disk.Root, "c");
        disk.Move(b, disk.Root, "a");
        Check(Refresh(tree, ref index) == RefreshOutcome.Updated, "swapped directories refresh");
        CheckSame(disk, index, "an unchanged child path below a replaced directory is not reused");
    }

    private static void CheckFallbacks()
    {
        var disk = new FakeDisk();
        Node a = disk.Create(disk.Root, "a", directory: true);
        var tree = disk.Open();
        EntryIndex index = Build(tree);

        disk.Lost = true;
        Check(Refresh(tree, ref index) == RefreshOutcome.Rebuild, "a journal gap rebuilds");
        disk.Lost = false;
        disk.Denied = a;
        disk.Create(a, "x", directory: false);
        Check(Refresh(tree, ref index) == RefreshOutcome.Rebuild, "a directory that became unreadable rebuilds");
        disk.Denied = null;
        Check(tree.Refresh(index, index.Bytes, CancellationToken.None, out EntryIndex? tooLarge) == RefreshOutcome.Rebuild
            && tooLarge is null, "an update over the budget rebuilds");
        disk.RootValid = false;
        disk.Log(disk.Outer.Id, 5);
        Check(Refresh(tree, ref index) == RefreshOutcome.Rebuild, "a changed root path rebuilds");
        disk.RootValid = true;

        index = Build(tree);
        disk.Create(disk.Outer, ".git", directory: true);
        disk.Write(disk.Outer, ".gitignore", "x");
        Check(Refresh(tree, ref index) == RefreshOutcome.Rebuild, "new rules above the root rebuild");
        index = Build(tree);
        CheckSame(disk, index, "rules above the root apply");
        disk.Create(disk.Root, ".git", directory: true);
        Check(Refresh(tree, ref index) == RefreshOutcome.Rebuild, "a root that becomes a repository rebuilds");

        disk.Unavailable = true;
        Check(!tree.TryBuild(static _ => { }, Budget, CancellationToken.None, out _, out _), "no journal, no tracked index");
        disk.Unavailable = false;
        Check(tree.TryBuild(static _ => { }, 100, CancellationToken.None, out ScanReport report, out EntryIndex? none)
            && report == default && none is null, "a build over the budget still completes");
    }

    private static void CheckEngineSources()
    {
        var disk = new FakeDisk();
        disk.Create(disk.Root, "a.cs", directory: false);
        var engine = new WorkerEngine(new FakeIndexSource(disk));
        var request = new Request("find", "*.cs");
        WorkerReply Execute() => engine.Execute(request, retain: true, Budget, CancellationToken.None);

        Check(Execute() is { Retained: true, Result: { Source: "build", UpToDate: true, Matched: 1 } }, "engine builds");
        Check(Execute() is { Retained: true, Result: { Source: "hit", UpToDate: true, Matched: 1 } }, "engine verifies a hit");
        disk.Create(disk.Root, "b.cs", directory: false);
        Check(Execute() is { Retained: true, Result: { Source: "update", UpToDate: true, Matched: 2 } }, "engine updates");
        Check(Execute() is { Retained: true, Result: { Source: "hit", Matched: 2 } }, "engine keeps the updated index");
        disk.Lost = true;
        disk.Create(disk.Root, "c.cs", directory: false);
        Check(Execute() is { Retained: true, Result: { Source: "build", UpToDate: true, Matched: 3 } }, "engine rebuilds after a gap");
        disk.Lost = false;
        disk.Unavailable = true;
        engine = new WorkerEngine(new FakeIndexSource(disk));
        Check(Execute().Result.Source == "build" && Execute() is { Result: { Source: "hit", UpToDate: false } },
            "a hit without a journal is marked as unverified");
    }

    // Every refresh must equal a full scan of the same tree, entry for entry and in the same order.
    private static void CheckRandomChanges()
    {
        string[] names = ["a", "b", "c", "d", "e.log", "bin", ".gitignore", ".git"];
        string[] ignoreTexts = ["", "a\n", "*.log\n", "/b/c\n!d\n", "c/\n", "b\n!b\n"];
        int updates = 0;
        for (int seed = 0; seed < 60; seed++)
        {
            var random = new Random(seed);
            var disk = new FakeDisk();
            if (seed % 2 == 0) disk.Create(disk.Outer, ".git", directory: true);
            var tree = disk.Open();
            EntryIndex index = Build(tree);
            for (int round = 0; round < 40; round++)
            {
                for (int change = random.Next(1, 4); change > 0; change--)
                {
                    List<Node> all = disk.Below(disk.Root);
                    List<Node> directories = all.FindAll(node => node.IsDirectory);
                    directories.Add(disk.Root);
                    Node parent = directories[random.Next(directories.Count)];
                    string name = names[random.Next(names.Length)];
                    Node? target = all.Count == 0 ? null : all[random.Next(all.Count)];
                    switch (random.Next(7))
                    {
                        case 0 or 1 or 2:
                            if (name == ".gitignore") disk.Write(parent, name, ignoreTexts[random.Next(ignoreTexts.Length)]);
                            else if (!parent.Children.ContainsKey(name)) disk.Create(parent, name, random.Next(3) != 0);
                            break;
                        case 3 when target is not null && random.Next(3) == 0:
                            disk.Delete(target);
                            break;
                        case 4 or 5 when target is not null && target != parent && !disk.Below(target).Contains(parent)
                            && !parent.Children.ContainsKey(name) && (name != ".gitignore" || !target.IsDirectory):
                            disk.Move(target, parent, name);
                            break;
                        case 6:
                            disk.Write(disk.Outer, ".gitignore", ignoreTexts[random.Next(ignoreTexts.Length)]);
                            break;
                    }
                }
                RefreshOutcome outcome = Refresh(tree, ref index);
                if (outcome == RefreshOutcome.Rebuild) index = Build(tree);
                else if (outcome == RefreshOutcome.Updated) updates++;
                CheckSame(disk, index, $"random seed {seed} round {round} ({outcome})");
            }
        }
        Check(updates > 500, "random changes mostly take the incremental path");
    }

    private static void CheckJournalRecords()
    {
        var record = new byte[64];
        BinaryPrimitives.WriteInt32LittleEndian(record, 64);
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(4), 2);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(8), 0x0005_0000_0000_0007);
        BinaryPrimitives.WriteUInt64LittleEndian(record.AsSpan(16), 0x0001_0000_0000_0009);
        var seen = new List<(ulong, ulong)>();
        Check(UsnChangeJournal.TryParse((byte[])[.. record, .. record], (id, parent) => seen.Add((id, parent)))
            && seen.Count == 2 && seen[1] == (0x0005_0000_0000_0007UL, 0x0001_0000_0000_0009UL), "journal records");
        Check(!UsnChangeJournal.TryParse(record.AsSpan(0, 63), (_, _) => { }), "truncated journal record");
        BinaryPrimitives.WriteUInt16LittleEndian(record.AsSpan(4), 3);
        Check(!UsnChangeJournal.TryParse(record, (_, _) => { }), "other record versions are not guessed at");
        BinaryPrimitives.WriteInt32LittleEndian(record, 0);
        Check(!UsnChangeJournal.TryParse(record, (_, _) => { }), "a zero record length cannot loop");
    }

    private static EntryIndex Build(IndexedTree tree)
    {
        Check(tree.TryBuild(static _ => { }, Budget, CancellationToken.None, out ScanReport report, out EntryIndex? index)
            && report == default && index is not null, "tracked build");
        return index!;
    }

    private static RefreshOutcome Refresh(IndexedTree tree, ref EntryIndex index)
    {
        RefreshOutcome outcome = tree.Refresh(index, Budget, CancellationToken.None, out EntryIndex? updated);
        Check((updated is not null) == (outcome == RefreshOutcome.Updated), "an index is returned only for an update");
        index = updated ?? index;
        return outcome;
    }

    private static void CheckSame(FakeDisk disk, EntryIndex index, string description)
    {
        var expected = new List<Entry>();
        Check(disk.Scan(expected.Add) == default, "reference scan");
        var actual = new List<Entry>();
        index.Visit(actual.Add, CancellationToken.None);
        Check(actual.ToArray().AsSpan().SequenceEqual(expected.ToArray()), description);
    }

    private static void Check(bool passed, string description)
    {
        if (!passed)
            throw new InvalidOperationException($"Indexed tree check failed ({description}).");
    }

    private sealed class Node(ulong id, string name, bool isDirectory)
    {
        internal ulong Id { get; } = id;
        internal string Name { get; set; } = name;
        internal bool IsDirectory { get; } = isDirectory;
        internal Node? Parent { get; set; }
        internal string Text { get; set; } = "";
        internal SortedDictionary<string, Node> Children { get; } = new(StringComparer.Ordinal);
    }

    private sealed class FakeDisk : IIdentifyingEnumerator, IChangeJournal
    {
        private readonly List<(ulong Id, ulong Parent)> _changes = [];
        private readonly Node _drive = new(5, "", true);
        private ulong _lastId = 100;

        internal FakeDisk()
        {
            Outer = Create(_drive, "outer", directory: true);
            Root = Create(Outer, "work", directory: true);
        }

        internal Node Outer { get; }
        internal Node Root { get; }
        internal Node? Denied { get; set; }
        internal bool Lost { get; set; }
        internal bool Unavailable { get; set; }
        internal bool RootValid { get; set; } = true;
        internal List<string> Reads { get; } = [];
        public ulong DirectoryId { get; private set; }

        internal IndexedTree Open() => new(TestRoot, new TreeAccess(this, this, path => Find(path)?.Id, ReadText,
            IsRepository, () => RootValid));

        internal ScanReport Scan(Action<Entry> accept) => new DirectoryTraversal(TestRoot, this, excludeDirectoryNames: true,
            CancellationToken.None, ReadText, IgnoreFiles.FindOuterRules(TestRoot.Extended, IsRepository, ReadText))
            .VisitTree("", depth: 0, accept);

        internal Node Create(Node parent, string name, bool directory)
        {
            var node = new Node(++_lastId, name, directory);
            Attach(node, parent, name);
            return node;
        }

        internal void Write(Node parent, string name, string text)
        {
            if (!parent.Children.TryGetValue(name, out Node? file)) file = Create(parent, name, directory: false);
            if (file.IsDirectory) return;
            file.Text = text;
            Log(file.Id, parent.Id);
        }

        internal void Move(Node node, Node parent, string name)
        {
            Detach(node);
            Attach(node, parent, name);
        }

        internal void Delete(Node node)
        {
            foreach (Node child in new List<Node>(node.Children.Values)) Delete(child);
            Detach(node);
        }

        internal List<Node> Below(Node node)
        {
            var result = new List<Node>();
            foreach (Node child in node.Children.Values)
            {
                result.Add(child);
                result.AddRange(Below(child));
            }
            return result;
        }

        internal void Log(ulong id, ulong parent) => _changes.Add((id, parent));

        public JournalMark? Mark() => Unavailable ? null : new JournalMark(1, _changes.Count);

        public bool TryRead(JournalMark from, Action<ulong, ulong> change, out JournalMark to)
        {
            to = new JournalMark(1, _changes.Count);
            if (Lost) return false;
            for (int i = (int)from.Next; i < _changes.Count; i++) change(_changes[i].Id, _changes[i].Parent);
            return true;
        }

        public ReadResult Read(string directoryPath, IEntrySink sink)
        {
            Reads.Add(directoryPath);
            Node node = Find(directoryPath) ?? throw new InvalidOperationException($"Missing directory {directoryPath}.");
            if (node == Denied) return new ReadResult(ReadOutcome.Denied, Win32Find.ErrorAccessDenied);
            DirectoryId = node.Id;
            foreach (Node child in node.Children.Values)
                sink.OnEntry(child.IsDirectory ? Win32Find.DirectoryAttribute : 0, child.Text.Length, child.Name);
            return new ReadResult(ReadOutcome.Complete, 0);
        }

        private bool IsRepository(string path) => Find(path)?.Children.ContainsKey(".git") == true;

        private string? ReadText(string path) => Find(path) is { IsDirectory: false } file ? file.Text : null;

        private Node? Find(string extendedPath)
        {
            Node? node = _drive;
            foreach (string part in extendedPath[@"\\?\C:".Length..].Split('\\', StringSplitOptions.RemoveEmptyEntries))
                node = node?.Children.GetValueOrDefault(part);
            return node;
        }

        private void Attach(Node node, Node parent, string name)
        {
            node.Name = name;
            node.Parent = parent;
            parent.Children.Add(name, node);
            Log(node.Id, parent.Id);
        }

        private void Detach(Node node)
        {
            node.Parent!.Children.Remove(node.Name);
            Log(node.Id, node.Parent.Id);
        }
    }

    private sealed class FakeIndexSource(FakeDisk disk) : IIndexSource
    {
        private readonly IndexedTree _tree = disk.Open();

        public ScanReport Visit(Action<Entry> accept, CancellationToken stop, string under = ".") => disk.Scan(accept);

        public bool TryBuild(Action<Entry> accept, long budgetBytes, CancellationToken stop, out ScanReport report,
            out EntryIndex? index) => _tree.TryBuild(accept, budgetBytes, stop, out report, out index);

        public RefreshOutcome Refresh(EntryIndex index, long budgetBytes, CancellationToken stop, out EntryIndex? updated) =>
            _tree.Refresh(index, budgetBytes, stop, out updated);
    }
}
