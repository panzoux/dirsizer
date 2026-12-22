namespace DirSizer.Agent;

internal static class UsageAggregateSelfTests
{
    private static readonly RootPath TestRoot = new(@"C:\Work\usage", @"\\?\C:\Work\usage");
    private static readonly UsageFileId SharedId = new(1, 2, 3);
    private static readonly ReadResult Complete = new(ReadOutcome.Complete, 0);
    private static readonly ReadResult Denied = new(ReadOutcome.Denied, Win32Find.ErrorAccessDenied);
    private const uint Directory = Win32Find.DirectoryAttribute;
    private const uint Reparse = Win32Find.ReparsePointAttribute;

    internal static void Run()
    {
        CheckSample();
        CheckSharedFileBudget();
        CheckSharedFileConflicts();
        CheckRootFilesAndExclusions();
        CheckPartial();
        CheckOrder();
        CheckOverflow();
    }

    private static void CheckSample()
    {
        UsageItem[] expected = [new("b", 3, 1_048_676, 12_288, 4_096, 0), new("a", 3, 201, 8_192, 4_096, 0)];
        var totals = new UsageTotals(6, 1_048_877, 16_384, 4_096, 0);

        FakeTree tree = Sample();
        UsageResult result = Scan(tree);
        Check(result.Code == 0 && result.Reason is null && result.Matched == 2 && !result.Truncated
            && result.Items.AsSpan().SequenceEqual(expected) && result.Totals == totals,
            "specified sample rows and totals");
        Check(result.Items[0].SingleLinkBytes == 8_192 && result.Items[1].SingleLinkBytes == 4_096
            && totals.SingleLinkBytes == 12_288, "single-link bytes omit shared allocation");
        Check(tree.Probed.ToArray().AsSpan().SequenceEqual(
            new[] { "a/tiny", "a/h1", "a/h2", "b/h3", "b/sparse", "b/empty" }), "whole groups are probed in turn");

        UsageResult reversed = Scan(Sample(reverse: true));
        Check(reversed.Items.AsSpan().SequenceEqual(expected) && reversed.Totals == totals,
            "consistent observations give the same output in reverse sibling order");
        UsageResult limited = Scan(Sample(), limit: 1);
        Check(limited.Code == 0 && limited.Matched == 2 && limited.Truncated
            && limited.Items.AsSpan().SequenceEqual(expected.AsSpan(0, 1)) && limited.Totals == totals,
            "limit retains the largest row and leaves overall totals intact");

        FakeTree failed = Sample();
        failed.AddFile("a/failed", 7, new(UsageProbeStatus.OpenFailed, OpenError: 32));
        UsageResult withFailed = Scan(failed);
        Check(withFailed.Code == 3 && withFailed.Reason == "partial"
            && withFailed.Totals == new UsageTotals(7, 1_048_884, 16_384, 4_096, 1)
            && withFailed.Items[1] == new UsageItem("a", 4, 208, 8_192, 4_096, 1),
            "failed path counts its enumerated logical bytes and remains unknown");

        UsageResult outside = Scan(Sample(includeThirdLink: false));
        Check(outside.Code == 0 && outside.Items[0].Path == "a" && outside.Items[0].SharedBytes == 4_096
            && outside.Totals == new UsageTotals(5, 1_048_777, 16_384, 4_096, 0),
            "reported link count keeps allocation shared when a name is outside the root");
    }

    private static void CheckSharedFileBudget()
    {
        UsageResult zero = Scan(Sample(), sharedFileLimit: 0);
        Check(zero.Code == 3 && zero.Totals == new UsageTotals(6, 1_048_877, 12_288, 0, 3)
            && zero.Items[0].UnknownFiles == 1 && zero.Items[1].UnknownFiles == 2,
            "zero ID capacity excludes every multi-link path");

        FakeTree tree = new();
        tree.AddFolder("a");
        tree.AddFolder("b");
        UsageFileId otherId = SharedId with { High = 9 };
        tree.AddFile("a/first", 10, Known(10, 20, 2, SharedId));
        tree.AddFile("a/over-budget", 20, Known(20, 40, 2, otherId));
        tree.AddFile("b/over-budget", 20, Known(20, 40, 2, otherId));
        tree.AddFile("b/first", 10, Known(10, 20, 2, SharedId));

        UsageResult one = Scan(tree, sharedFileLimit: 1);
        UsageItem[] expected = [new("a", 2, 30, 20, 20, 1), new("b", 2, 30, 20, 20, 1)];
        Check(one.Code == 3 && one.Totals == new UsageTotals(4, 60, 20, 20, 2)
            && one.Items.AsSpan().SequenceEqual(expected),
            "known IDs remain countable and new IDs stay unknown at capacity");
    }

    private static void CheckSharedFileConflicts()
    {
        FakeTree tree = new();
        tree.AddFolder("a");
        tree.AddFolder("b");
        tree.AddFile("a/original", 100, Known(100, 4_096, 3, SharedId));
        tree.AddFile("b/logical-changed", 101, Known(101, 4_096, 3, SharedId));
        tree.AddFile("b/allocation-changed", 100, Known(100, 8_192, 3, SharedId));
        tree.AddFile("b/links-changed", 100, Known(100, 4_096, 4, SharedId));
        tree.AddFile("b/unchanged", 100, Known(100, 4_096, 3, SharedId));

        UsageResult result = Scan(tree);
        Check(result.Code == 3 && result.Totals == new UsageTotals(5, 501, 4_096, 4_096, 3)
            && result.Items[0] == new UsageItem("a", 1, 100, 4_096, 4_096, 0)
            && result.Items[1] == new UsageItem("b", 4, 401, 4_096, 4_096, 3),
            "conflicts retain the first file observation and can precede a valid link in the same group");
    }

    private static void CheckRootFilesAndExclusions()
    {
        FakeTree tree = new();
        tree.AddFile("root-link1", 10, Known(10, 20, 3, SharedId));
        foreach (string name in new[] { ".git", "bin", "obj", "node_modules", "artifacts", "dist" })
        {
            tree.AddFolder(name);
            tree.AddFile(name + "/data", 1, Known(1, 2));
        }
        tree.AddFolder("empty");
        tree.AddFolder("obj/deep");
        tree.AddFile("obj/deep/link", 10, Known(10, 20, 3, SharedId));
        tree.AddFile("root-link2", 10, Known(10, 20, 3, SharedId));
        tree.AddReparse("file-link", directory: false);
        tree.AddReparse("obj/directory-link", directory: true);

        UsageResult result = Scan(tree);
        Check(result.Code == 0 && result.Skipped == 0 && result.SkippedReparse == 2 && result.Matched == 8
            && result.Items[^1] == new UsageItem("empty", 0, 0, 0, 0, 0)
            && result.Totals == new UsageTotals(9, 36, 32, 20, 0), "empty, named and nested groups and reparse exclusions");
        Check(result.Items[0] == new UsageItem("obj", 2, 11, 22, 20, 0)
            && result.Items[1] == new UsageItem(".", 2, 20, 20, 20, 0),
            "root files form one deduplicated group and share file identity with descendant groups");
    }

    private static void CheckPartial()
    {
        FakeTree changed = new();
        changed.AddFile("changed", 99, new(UsageProbeStatus.ChangedType));
        UsageResult replaced = Scan(changed);
        Check(replaced.Code == 3 && replaced.Reason == "partial" && replaced.Items.Length == 0
            && replaced.Skipped == 0 && replaced.SkippedReparse == 0 && replaced.Totals == default(UsageTotals),
            "a changed type contributes no metrics and still makes the result partial");

        FakeTree tree = new();
        tree.AddFolder("denied");
        tree.AddFolder("read");
        tree.DeniedDirectories.Add("denied");
        tree.AddFile("denied/partial-entry", 20, Known(21, 32));
        tree.AddFile("read/missing-id", 40, new(UsageProbeStatus.MetadataUnavailable, 41));
        tree.AddFile("read/missing-standard", 60, new(UsageProbeStatus.MetadataUnavailable));
        UsageResult result = Scan(tree);
        Check(result.Code == 3 && result.Skipped == 1 && result.SkippedReparse == 0 && result.Matched == 2
            && result.Totals == new UsageTotals(3, 122, 32, 0, 2),
            "partially read child keeps observed files and unknown metadata keeps the best available logical length");

        tree.DeniedDirectories.Add("");
        UsageResult failure = Scan(tree, sort: UsageSort.Logical);
        Check(failure.Code == 1 && failure.Reason == "root_unreadable" && failure.Totals is null
            && failure.Items.Length == 0 && failure.Matched == 0 && failure.Skipped == 0
            && failure.SkippedReparse == 0 && !failure.Truncated && failure.Sort == UsageSort.Logical,
            "incomplete root enumeration is fatal");
        UsageResult invalid = UsageAggregator.Scan(@"\\server\share\docs", UsageSort.Allocated, 30);
        Check(invalid.Code == 2 && invalid.Reason == "invalid_request" && invalid.Totals is null,
            "production entry point retains M1 root validation");
    }

    private static void CheckOrder()
    {
        FakeTree tree = new();
        tree.AddFolder("z");
        tree.AddFile("z/data", 100, Known(100, 50));
        tree.AddFolder("b");
        tree.AddFile("b/data", 90, Known(90, 100));
        tree.AddFolder("a");
        tree.AddFile("a/data", 20, Known(20, 100));
        tree.AddFolder("A");
        tree.AddFile("A/data", 20, Known(20, 100));

        UsageResult allocated = Scan(tree, limit: 2);
        UsageResult logical = Scan(tree, sort: UsageSort.Logical, limit: 2);
        Check(allocated.Items.Length == 2 && allocated.Items[0].Path == "A" && allocated.Items[1].Path == "a"
            && allocated.Truncated && allocated.Matched == 4 && allocated.Sort == UsageSort.Allocated,
            "allocation ties use M1's case-insensitive then ordinal path order");
        Check(logical.Items.Length == 2 && logical.Items[0].Path == "z" && logical.Items[1].Path == "b"
            && logical.Truncated && logical.Totals == allocated.Totals && logical.Sort == UsageSort.Logical,
            "logical byte ordering changes the retained rows");
    }

    private static void CheckOverflow()
    {
        foreach (bool logical in new[] { true, false })
        {
            FakeTree tree = new();
            tree.AddFolder("a");
            tree.AddFolder("b");
            tree.AddFile("a/large", 0, logical ? Known(long.MaxValue, 0) : Known(0, long.MaxValue));
            tree.AddFile("b/small", 1, Known(1, 1));
            UsageResult result = Scan(tree, limit: 1);
            Check(result.Code == 1 && result.Reason == "overflow" && result.Totals is null && result.Items.Length == 0
                && result.Matched == 0 && !result.Truncated, $"checked overall {(logical ? "logical" : "allocated")} bytes");
        }
    }

    private static FakeTree Sample(bool reverse = false, bool includeThirdLink = true)
    {
        FakeTree tree = new();
        tree.AddFolder(reverse ? "b" : "a");
        tree.AddFolder(reverse ? "a" : "b");
        tree.AddFile("a/tiny", 1, Known(1, 4_096));
        tree.AddFile("a/h1", 100, Known(100, 4_096, 3, SharedId));
        tree.AddFile("a/h2", 100, Known(100, 4_096, 3, SharedId));
        if (includeThirdLink)
            tree.AddFile("b/h3", 100, Known(100, 4_096, 3, SharedId));
        tree.AddFile("b/sparse", 1_048_576, Known(1_048_576, 8_192));
        tree.AddFile("b/empty", 0, Known(0, 0));
        return tree;
    }

    private static UsageProbeResult Known(long logical, long allocated, uint links = 1, UsageFileId? id = null) =>
        new(UsageProbeStatus.Success, logical, allocated, links, id);

    private static UsageResult Scan(FakeTree tree, UsageSort sort = UsageSort.Allocated, int limit = 30,
        int sharedFileLimit = 100_000) =>
        UsageAggregator.Scan(TestRoot, sort, limit, tree, tree, sharedFileLimit);

    private static void Check(bool passed, string description)
    {
        if (!passed)
            throw new InvalidOperationException($"Usage aggregation check failed ({description}).");
    }

    private sealed class FakeTree : IDirectoryEnumerator, IUsageProbe
    {
        private readonly Dictionary<string, List<FakeEntry>> _entries = new(StringComparer.Ordinal) { [""] = [] };
        private readonly Dictionary<string, UsageProbeResult> _files = new(StringComparer.Ordinal);

        internal HashSet<string> DeniedDirectories { get; } = new(StringComparer.Ordinal);
        internal List<string> Probed { get; } = [];

        internal void AddFolder(string path)
        {
            AddEntry(path, Directory, 0);
            _entries.Add(path, []);
        }

        internal void AddFile(string path, long enumeratedLength, UsageProbeResult result)
        {
            AddEntry(path, 0, enumeratedLength);
            _files.Add(path, result);
        }

        internal void AddReparse(string path, bool directory) =>
            AddEntry(path, directory ? Directory | Reparse : Reparse, 0);

        private void AddEntry(string path, uint attributes, long length)
        {
            int slash = path.LastIndexOf('/');
            string parent = slash < 0 ? "" : path[..slash];
            _entries[parent].Add(new FakeEntry(path[(slash + 1)..], attributes, length));
        }

        public ReadResult Read(string directoryPath, IEntrySink sink)
        {
            string path = Relative(directoryPath);
            foreach (FakeEntry entry in _entries[path])
                sink.OnEntry(entry.Attributes, entry.Length, entry.Name);
            return DeniedDirectories.Contains(path) ? Denied : Complete;
        }

        UsageProbeResult IUsageProbe.Read(string extendedPath)
        {
            string path = Relative(extendedPath);
            Probed.Add(path);
            return _files[path];
        }

        private static string Relative(string extendedPath)
        {
            if (extendedPath == TestRoot.Extended)
                return "";
            Check(extendedPath.StartsWith(TestRoot.Extended + @"\", StringComparison.Ordinal), "extended path under test root");
            return extendedPath[(TestRoot.Extended.Length + 1)..].Replace('\\', '/');
        }

        private readonly record struct FakeEntry(string Name, uint Attributes, long Length);
    }
}
