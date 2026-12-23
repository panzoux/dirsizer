namespace DirSizer.Agent;

internal static class ScanSelfTests
{
    private static readonly RootPath TestRoot = new(@"C:\Work\bin", @"\\?\C:\Work\bin");
    private const uint Directory = Win32Find.DirectoryAttribute;
    private const uint Reparse = Win32Find.ReparsePointAttribute;
    private static readonly ReadResult Complete = new(ReadOutcome.Complete, 0);
    private static readonly ReadResult Denied = new(ReadOutcome.Denied, Win32Find.ErrorAccessDenied);

    internal static void Run()
    {
        CheckRootValidation();
        CheckTraversal();
        CheckUnderPruning();
        CheckDepthLimit();
        CheckRootDenied();
        CheckGroupTraversal();
        CheckCancellation();
    }

    private static void CheckRootValidation()
    {
        var checks = new List<string>();
        FileAttributes ReadDirectoryAttributes(string path)
        {
            checks.Add(path);
            return FileAttributes.Directory;
        }

        DriveType ReadFixedDrive(string drive)
        {
            Check(drive == @"C:\", "drive root passed to drive lookup");
            return DriveType.Fixed;
        }

        Check(RootValidation.Validate("C:/Work/unused/../bin/", out RootPath root,
                ReadDirectoryAttributes, ReadFixedDrive) is null && root == TestRoot,
            "normalization accepts a root named bin");
        string[] ancestors = [@"\\?\C:\", @"\\?\C:\Work", TestRoot.Extended];
        Check(checks.ToArray().AsSpan().SequenceEqual(ancestors), "attribute checks run from the drive down");

        static FileAttributes UnexpectedRead(string path) =>
            throw new InvalidOperationException($"Unexpected attribute lookup for {path}.");

        foreach (string invalid in new[] { " ", "C:", "C:/", @"\\server\share\repo", "//server/share/repo",
                     @"\\?\C:\Work", @"\\.\C:\Work", @"\\?\Volume{abc}\Work", @"C:\Work\*", @"C:\Work:stream" })
            Check(RootValidation.Validate(invalid, out _, UnexpectedRead, ReadFixedDrive) == "invalid_request",
                $"rejects unsupported root {invalid}");

        Check(RootValidation.Validate(TestRoot.Display, out _, UnexpectedRead, _ => DriveType.Network) == "invalid_request",
            "rejects mapped network drive");
        Check(RootValidation.Validate(TestRoot.Display, out _, UnexpectedRead, _ => DriveType.NoRootDirectory) == "root_unreadable",
            "missing drive is unreadable");
        Check(RootValidation.Validate(TestRoot.Display, out _, path => path switch
            {
                @"\\?\C:\" => FileAttributes.Directory,
                @"\\?\C:\Work" => FileAttributes.Directory | FileAttributes.ReparsePoint,
                _ => UnexpectedRead(path)
            }, ReadFixedDrive) == "invalid_request", "rejects a reparse ancestor before reading through it");
        Check(RootValidation.Validate(TestRoot.Display, out _, path => path == TestRoot.Extended
                ? FileAttributes.Directory | FileAttributes.ReparsePoint : FileAttributes.Directory, ReadFixedDrive) == "invalid_request",
            "rejects a reparse root");
        Check(RootValidation.Validate(TestRoot.Display, out _, path => path == TestRoot.Extended
                ? FileAttributes.Normal : FileAttributes.Directory, ReadFixedDrive) == "invalid_request", "rejects a file root");
        Check(RootValidation.Validate(TestRoot.Display, out _, path => path == TestRoot.Extended
                ? throw new FileNotFoundException() : FileAttributes.Directory, ReadFixedDrive) == "root_unreadable",
            "missing root is unreadable");
        Check(RootValidation.Validate(TestRoot.Display, out _, path => path == TestRoot.Extended
                ? throw new UnauthorizedAccessException() : FileAttributes.Directory, ReadFixedDrive) == "root_unreadable",
            "inaccessible root is unreadable");
    }

    private static void CheckTraversal()
    {
        var enumerator = new FakeEnumerator((path, sink) =>
        {
            switch (path[TestRoot.Extended.Length..])
            {
                case "":
                    sink.OnEntry(Directory, 123, "Src");
                    sink.OnEntry(Directory, 0, "src2");
                    sink.OnEntry(Directory, 0, "Empty");
                    sink.OnEntry(Directory, 0, "Denied");
                    sink.OnEntry(0, 1, "Root.txt");
                    foreach (string excluded in new[] { ".Git", "BIN", "oBj", "NODE_MODULES", "Artifacts", "Dist" })
                        sink.OnEntry(Directory, 0, excluded);
                    sink.OnEntry(Directory | Reparse, 0, "LinkDir");
                    sink.OnEntry(Reparse, 1, "LinkFile.cs");
                    return Complete;
                case @"\Src":
                    sink.OnEntry((uint)FileAttributes.Hidden, 0, "A.cs");
                    sink.OnEntry(Directory, 0, "日本");
                    sink.OnEntry(0, 3, "obj");
                    return Complete;
                case @"\Src\日本":
                    sink.OnEntry(0, 4_294_967_299, "B.CS");
                    return Complete;
                case @"\src2":
                    sink.OnEntry(0, 2, "Z.cs");
                    return Complete;
                case @"\Empty":
                    return Complete;
                case @"\Denied":
                    return Denied;
                default:
                    throw new InvalidOperationException($"Traversal opened an unexpected directory {path}.");
            }
        });
        var traversal = new DirectoryTraversal(TestRoot, enumerator, excludeDirectoryNames: true, CancellationToken.None);
        var entries = new List<Entry>();
        ScanReport report = traversal.VisitTree("", depth: 0, entries.Add);

        Check(report == new ScanReport(1, null) && traversal.SkippedReparse == 2, "only denied child contributes to partial");
        Entry[] expected =
        [
            new("Src", true, 0), new("src2", true, 0), new("Empty", true, 0), new("Denied", true, 0), new("Root.txt", false, 1),
            new(".Git", true, 0, true), new("BIN", true, 0, true), new("oBj", true, 0, true),
            new("NODE_MODULES", true, 0, true), new("Artifacts", true, 0, true), new("Dist", true, 0, true),
            new("src2/Z.cs", false, 2), new("Src/A.cs", false, 0), new("Src/日本", true, 0), new("Src/obj", false, 3),
            new("Src/日本/B.CS", false, 4_294_967_299)
        ];
        Check(entries.ToArray().AsSpan().SequenceEqual(expected), "entries keep names, zero lengths and parent-first relative paths");
        string[] reads = [TestRoot.Extended, TestRoot.Extended + @"\Denied", TestRoot.Extended + @"\Empty",
            TestRoot.Extended + @"\src2", TestRoot.Extended + @"\Src", TestRoot.Extended + @"\Src\日本"];
        Check(enumerator.Reads.ToArray().AsSpan().SequenceEqual(reads), "excluded directories are never opened");
    }

    private static void CheckUnderPruning()
    {
        string[] Reads(string under)
        {
            var enumerator = new FakeEnumerator((path, sink) =>
            {
                switch (path[TestRoot.Extended.Length..])
                {
                    case "":
                        foreach (string name in new[] { "Src", "src2", "bin", "other" })
                            sink.OnEntry(Directory, 0, name);
                        break;
                    case @"\Src":
                        sink.OnEntry(Directory, 0, "sub");
                        sink.OnEntry(Directory, 0, "sibling");
                        break;
                    case @"\Src\sub":
                        sink.OnEntry(Directory, 0, "deep");
                        break;
                }
                return Complete;
            });
            var traversal = new DirectoryTraversal(TestRoot, enumerator, excludeDirectoryNames: true, CancellationToken.None);
            Check(traversal.VisitTree("", depth: 0, _ => { }, under) == default, "pruned walk completes");
            return enumerator.Reads.ConvertAll(path => path[TestRoot.Extended.Length..]).ToArray();
        }

        Check(Reads("src/SUB").AsSpan().SequenceEqual(new[] { "", @"\Src", @"\Src\sub", @"\Src\sub\deep" }),
            "under opens only its ancestors and descendants, ignoring case");
        Check(Reads("bin/x").AsSpan().SequenceEqual(new[] { "" }), "under does not open an excluded directory");
        Check(Reads("sr").AsSpan().SequenceEqual(new[] { "" }), "under compares whole path components");
        Check(Reads(".").Length == 7, "the default visits everything");
    }

    private static void CheckDepthLimit()
    {
        var enumerator = new FakeEnumerator((path, sink) =>
        {
            int depth = (path.Length - TestRoot.Extended.Length) / 2;
            Check(depth <= 256, "depth 257 is never opened");
            if (depth == 256)
                sink.OnEntry(0, 0, "AtLimit.cs");
            sink.OnEntry(Directory, 0, "d");
            return Complete;
        });
        var traversal = new DirectoryTraversal(TestRoot, enumerator, excludeDirectoryNames: true, CancellationToken.None);
        var entries = new List<Entry>();
        Check(traversal.VisitTree("", depth: 0, entries.Add) == new ScanReport(1, null), "depth limit contributes to partial");
        Check(enumerator.Reads.Count == 257 && entries.Count == 257 && entries[^2].IsDirectory
            && entries[^2].RelativePath.Length == 511 && entries[^1] == new Entry(entries[^2].RelativePath + "/AtLimit.cs", false, 0),
            "depth 256 directory and its files are emitted");
    }

    private static void CheckRootDenied()
    {
        var enumerator = new FakeEnumerator((_, _) => Denied);
        var traversal = new DirectoryTraversal(TestRoot, enumerator, excludeDirectoryNames: true, CancellationToken.None);
        ScanReport report = traversal.VisitTree("", depth: 0, _ => throw new InvalidOperationException("Unexpected entry."));
        Check(report == new ScanReport(0, "root_unreadable") && enumerator.Reads.Count == 1, "root denied is fatal");
    }

    private static void CheckGroupTraversal()
    {
        var enumerator = new FakeEnumerator((path, sink) =>
        {
            if (path == TestRoot.Extended)
            {
                sink.OnEntry(Directory, 0, "BIN");
                sink.OnEntry(Reparse, 0, "FileLink");
                return Complete;
            }
            Check(path == TestRoot.Extended + @"\BIN", "group starting directory uses the validated root");
            sink.OnEntry(0, 5, "Data");
            return Denied;
        });
        var traversal = new DirectoryTraversal(TestRoot, enumerator, excludeDirectoryNames: false, CancellationToken.None);
        var entries = new List<Entry>();
        Check(traversal.ReadDirectory("", depth: 0, entries.Add) == Complete && entries.Count == 1
            && entries[0] == new Entry("BIN", true, 0) && enumerator.Reads.Count == 1,
            "one-level enumeration can include an excluded name");
        Check(traversal.VisitTree(entries[0].RelativePath, depth: 1, entries.Add) == new ScanReport(1, null)
            && entries.Count == 2 && entries[1] == new Entry("BIN/Data", false, 5) && traversal.SkippedReparse == 1
            && traversal.GetExtendedPath(entries[1].RelativePath) == TestRoot.Extended + @"\BIN\Data",
            "group walk keeps entries from an incomplete child read and shares skip counts");
    }

    private static void CheckCancellation()
    {
        using var stop = new CancellationTokenSource();
        var enumerator = new FakeEnumerator((_, sink) =>
        {
            sink.OnEntry(0, 0, "First");
            sink.OnEntry(0, 0, "Second");
            return Complete;
        });
        var traversal = new DirectoryTraversal(TestRoot, enumerator, excludeDirectoryNames: true, stop.Token);
        int received = 0;
        try
        {
            traversal.VisitTree("", depth: 0, _ =>
            {
                received++;
                stop.Cancel();
            });
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == stop.Token && received == 1)
        {
            return;
        }
        throw new InvalidOperationException("Traversal did not stop during the read.");
    }

    private static void Check(bool passed, string description)
    {
        if (!passed)
            throw new InvalidOperationException($"Scan check failed ({description}).");
    }

    private sealed class FakeEnumerator(Func<string, IEntrySink, ReadResult> read) : IDirectoryEnumerator
    {
        internal List<string> Reads { get; } = [];

        public ReadResult Read(string directoryPath, IEntrySink sink)
        {
            Reads.Add(directoryPath);
            return read(directoryPath, sink);
        }
    }
}
