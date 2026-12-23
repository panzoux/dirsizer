// The unified dirsizer.exe's own tests: the selector/adapter/CLI layer unique to this project. DirSizer.Fs.Core's
// own 39 tests already cover the engine and run via dirsizer-fs.exe --self-test; this file does not repeat them.

// Named DirSizerSelfTest, not SelfTest, to avoid colliding with DirSizer.Fs.Core's own internal SelfTest record
// (visible here via InternalsVisibleTo).
readonly record struct DirSizerSelfTest(string Name, Action Body);

static class DirSizerSelfTests
{
    // Returns the process exit code: 0 if no test failed.
    public static int Run()
    {
        var tests = new List<DirSizerSelfTest>
        {
            new("selector picks filesystem (Step 1, the only strategy)", ScanStrategySelectorPicksFileSystem),
            new("unified result matches FsScanner.Scan's own result at the substance level", UnifiedResultMatchesFileSystemScannerSubstance),
            new("--enumerator and other strategy-naming flags are rejected: not part of this CLI", UnifiedCliOptionsRejectsEnumeratorAndStrategyFlags),
            new("filename and root-relative filters agree across scan engines", FilteredScans),
            new("options: defaults and the documented set are accepted", UnifiedCliOptionsAcceptsTheDocumentedSet),
            new("selector moves to the next strategy only on StrategyUnavailableException, nothing else", SelectorFallsBackOnlyOnStrategyUnavailable),
            new("selector tries two levels: mft unavailable, fsctl available", SelectorTriesTwoLevelsOfFallback),
            new("text Summary line: strategy and path first, unreadable next to directories_scanned, total bytes", TextSummaryIncludesBytes),
        };

        var failed = 0;
        foreach (var test in tests)
        {
            try
            {
                test.Body();
                Console.WriteLine($"ok    {test.Name}");
            }
            catch (Exception exception)
            {
                failed++;
                Console.WriteLine($"FAIL  {test.Name}: {exception.Message}");
            }
        }
        Console.WriteLine(failed == 0 ? $"{tests.Count} self-tests passed, 0 skipped." : $"{failed} of {tests.Count} self-tests FAILED.");
        return failed == 0 ? 0 : 1;
    }

    static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    static void AssertEqual<T>(T expected, T actual, string what)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual)) throw new Exception($"{what}: expected {expected}, got {actual}");
    }

    // A small fixture: a couple of files and a subdirectory, enough to exercise root/root-children/directories.
    static TempTree Fixture()
    {
        var tree = new TempTree();
        tree.MakeFile("a.bin", 1001);
        tree.MakeFile("sub\\b.bin", 2002);
        return tree;
    }

    static void ScanStrategySelectorPicksFileSystem()
    {
        using var tree = Fixture();
        var result = ScanStrategySelector.Scan(tree.Root, new UnifiedScanOptions(25, false, true, false, 0));
        AssertEqual("filesystem", result.Strategy, "strategy");
        AssertEqual(3003L, result.Root.Size, "root size (1001 + 2002)");
    }

    static void UnifiedResultMatchesFileSystemScannerSubstance()
    {
        using var tree = Fixture();
        var options = new UnifiedScanOptions(25, true, true, false, 0);
        var unified = new FileSystemStrategy().Scan(tree.Root, options);

        var settings = new ScanSettings(FsOptions.DefaultWorkers, 25, true, false);
        var fsResult = FsScanner.Scan(tree.Root, settings);
        var c = fsResult.Counters;

        AssertEqual(fsResult.Root.Size, unified.Root.Size, "root size");
        AssertEqual(c.DirectoriesScanned, unified.DirectoriesScanned, "directories_scanned");
        AssertEqual(c.DirectoriesDenied + c.DirectoriesFailed, unified.Unreadable, "unreadable");
        AssertEqual(c.Files, unified.FileCount, "file_count");
        AssertEqual(fsResult.Directories.Length, unified.Directories.Length, "directories count");
        AssertEqual(fsResult.Files.Length, unified.Files.Length, "files count");

        var expectedDirs = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in fsResult.Directories) expectedDirs.Add($"{item.Path}={item.Size}");
        var actualDirs = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in unified.Directories) actualDirs.Add($"{item.Path}={item.Size}");
        Assert(expectedDirs.SetEquals(actualDirs), "directories (path, size) must match one-to-one");

        var expectedFiles = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in fsResult.Files) expectedFiles.Add($"{item.Path}={item.Size}");
        var actualFiles = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var item in unified.Files) actualFiles.Add($"{item.Path}={item.Size}");
        Assert(expectedFiles.SetEquals(actualFiles), "files (path, size) must match one-to-one");
    }

    static void UnifiedCliOptionsRejectsEnumeratorAndStrategyFlags()
    {
        AssertThrows(() => UnifiedCliOptions.Parse(["x", "--enumerator=find"]), "--enumerator is not a recognized option");
        AssertThrows(() => UnifiedCliOptions.Parse(["x", "--enumerator"]), "--enumerator (bare) is not a recognized option");
        AssertThrows(() => UnifiedCliOptions.Parse(["x", "--strategy=mft"]), "--strategy is not a recognized option");
    }

    static void AssertThrows(Action action, string what)
    {
        try
        {
            action();
        }
        catch (ArgumentException)
        {
            return;
        }
        throw new Exception($"{what}: expected ArgumentException, nothing was thrown");
    }

    static void UnifiedCliOptionsAcceptsTheDocumentedSet()
    {
        var defaults = UnifiedCliOptions.Parse([@"C:\"]);
        AssertEqual(@"C:\", defaults.Root, "path");
        AssertEqual(25, defaults.Top, "default top");
        AssertEqual(0, defaults.Workers, "default workers (automatic)");
        Assert(!defaults.Dirs && !defaults.Files && !defaults.Json && !defaults.Strict && !defaults.Benchmark, "default flags");

        var all = UnifiedCliOptions.Parse([@"D:\data", "--top=7", "--files", "--json", "--strict", "--benchmark", "--workers", "3"]);
        AssertEqual(7, all.Top, "--top=N");
        AssertEqual(3, all.Workers, "--workers N");
        Assert(all.Files && all.Json && all.Strict && all.Benchmark, "flags");
    }

    // A fake IScanStrategy whose Scan() either throws StrategyUnavailableException, throws something else, or
    // returns a fixed result -- lets the selector's fallback logic be driven deterministically, without a real
    // NTFS/admin environment. Mirrors FallbackEnumerator's own test shape from the enumerator-fallback work.
    sealed class FakeStrategy(string name, Func<UnifiedScanResult> behavior) : IScanStrategy
    {
        public string Name => name;
        public UnifiedScanResult Scan(string rootPath, UnifiedScanOptions options) => behavior();
    }

    static UnifiedScanResult FixedResult(string strategy) =>
        new("C:\\", 25, new UnifiedItem("C:\\", 1), [], [], [], 1, 0, 0, [], strategy, null, null, 1.0);

    static void SelectorFallsBackOnlyOnStrategyUnavailable()
    {
        // Case 1: the first strategy is unavailable -> the second one's result is returned.
        IScanStrategy[] unavailableThenReal =
        [
            new FakeStrategy("fake-unavailable", () => throw new StrategyUnavailableException("fake-unavailable", new InvalidOperationException("no access"))),
            new FakeStrategy("fake-real", () => FixedResult("fake-real")),
        ];
        var result1 = ScanStrategySelector.Scan("C:\\", new UnifiedScanOptions(25, false, true, false, 0), unavailableThenReal);
        AssertEqual("fake-real", result1.Strategy, "case 1: falls through to the second strategy");

        // Case 2: the first strategy succeeds -> its own result is returned, the second is never reached.
        var secondCalled = false;
        IScanStrategy[] realThenTracked =
        [
            new FakeStrategy("fake-real", () => FixedResult("fake-real")),
            new FakeStrategy("fake-unreached", () => { secondCalled = true; return FixedResult("fake-unreached"); }),
        ];
        var result2 = ScanStrategySelector.Scan("C:\\", new UnifiedScanOptions(25, false, true, false, 0), realThenTracked);
        AssertEqual("fake-real", result2.Strategy, "case 2: the first strategy's own result is used");
        Assert(!secondCalled, "case 2: the second strategy is never called once the first succeeds");

        // Case 3: any other exception is not caught -- it must propagate, not be treated as unavailable.
        IScanStrategy[] throwsOther = [new FakeStrategy("fake-broken", () => throw new InvalidOperationException("a real scan failure"))];
        try
        {
            ScanStrategySelector.Scan("C:\\", new UnifiedScanOptions(25, false, true, false, 0), throwsOther);
            throw new Exception("case 3: expected InvalidOperationException to propagate, nothing was thrown");
        }
        catch (InvalidOperationException exception)
        {
            AssertEqual("a real scan failure", exception.Message, "case 3: the real exception, not swallowed or replaced");
        }
    }

    static void SelectorTriesTwoLevelsOfFallback()
    {
        // A fake MFT-shaped strategy unavailable, a fake FSCTL-shaped strategy available: proves the chain
        // tries strategies in order past more than one failure, not just one (Step 3's own new coverage --
        // Task 7's test above only ever had one failing strategy ahead of the real one).
        IScanStrategy[] mftUnavailableFsctlAvailable =
        [
            new FakeStrategy("mft", () => throw new StrategyUnavailableException("mft", new InvalidOperationException("no access"))),
            new FakeStrategy("fsctl", () => FixedResult("fsctl")),
            new FakeStrategy("filesystem", () => throw new Exception("must not be reached: fsctl already succeeded")),
        ];
        var result = ScanStrategySelector.Scan("C:\\", new UnifiedScanOptions(25, false, true, false, 0), mftUnavailableFsctlAvailable);
        AssertEqual("fsctl", result.Strategy, "the second strategy's result is used when the first is unavailable");
    }

    static void FilteredScans()
    {
        using var tree = new TempTree();
        tree.MakeFile("root.dll", 800);
        tree.MakeFile(@"src\x.DLL", 7);
        tree.MakeFile(@"src\内\y.dll", 11);
        tree.MakeFile(@"src\empty.dll", 0);
        tree.MakeFile(@"src\内\ignore.txt", 900);
        tree.MakeFile(@"outside\z.dll", 1000);

        var records = new Dictionary<ulong, FileRecord>();
        void Add(ulong id, ulong parent, string name, long size, bool directory = false)
        {
            records[id] = new FileRecord(new FileRef(id), 0, directory)
                { Parent = new FileRef(parent), DisplayName = name, LogicalSize = size };
        }
        Add(5, 0, "", 0, true);
        Add(10, 5, "src", 0, true);
        Add(11, 10, "内", 0, true);
        Add(12, 5, "outside", 0, true);
        Add(20, 5, "root.dll", 800);
        Add(21, 10, "x.DLL", 7);
        Add(22, 11, "y.dll", 11);
        Add(23, 10, "empty.dll", 0);
        Add(24, 11, "ignore.txt", 900);
        Add(25, 12, "z.dll", 1000);

        foreach (var (path, bytes, count, largest) in new (string, long, long, long)[]
        {
            ("src/**", 18, 3, 11), (@"SRC\*.dll", 7, 2, 7), ("*.dll", 800, 1, 800),
            ("**/**/?.dll", 1018, 3, 1000), ("**/src/**/*.dll", 18, 3, 11), ("absent/**", 0, 0, 0)
        })
        {
            var options = UnifiedCliOptions.Parse([tree.Root, "--filter=*.Dll", "--path-filter", path, "--files", "--top=1", "--json"]).ToUnifiedScanOptions();
            var fs = new FileSystemStrategy().Scan(tree.Root, options);
            AssertEqual(bytes, fs.Root.Size, path);
            AssertEqual(count, fs.FileCount, path);
            AssertEqual(largest, fs.Files.Length == 0 ? 0 : fs.Files[0].Size, path);
            AssertEqual(0, fs.Directories.Length, "--files only");

            foreach (var record in records.Values) record.Size = 0;
            var selection = new NtfsSelection(options);
            selection.AddFileSizes(records);
            SizeAggregator.AggregateDirectories(records);
            var result = selection.Finish(records);
            AssertEqual(bytes, records[5].Size, path);
            AssertEqual(count, result.FileCount, path);
            AssertEqual(4L, result.DirectoryCount, "NTFS directory count");
            AssertEqual(0, result.Directories.Count, "--files only on NTFS");
            AssertEqual(largest, result.Files.Count == 0 ? 0 : result.Files[0].LogicalSize, path);
        }

        AssertThrows(() => UnifiedCliOptions.Parse([tree.Root, "--filter", "--files"]), "missing pattern");
        AssertThrows(() => UnifiedCliOptions.Parse([tree.Root, "--path-filter=C:/src/**"]), "absolute pattern");
        var forced = UnifiedCliOptions.Parse([tree.Root, "--mft"]);
        AssertThrows(() => ScanStrategySelector.Scan(tree.Root, forced.ToUnifiedScanOptions()), "forced MFT rejects subdirectory");
    }


    static void TextSummaryIncludesBytes()
    {
        var result = FixedResult("mft") with { Volume = @"C:\", DirectoriesScanned = 42, Unreadable = 3, FileCount = 100 };
        var options = UnifiedCliOptions.Parse([@"C:\"]);
        var output = new StringWriter();
        UnifiedOutput.Write(result, options, output, new StringWriter());
        string? summary = null;
        foreach (var line in output.ToString().Split('\n'))
        {
            if (line.StartsWith("strategy=")) summary = line;
        }
        Assert(summary is not null, "the Summary line is printed");
        Assert(summary!.StartsWith("strategy=mft path=C:\\ "), $"strategy and path come first: {summary}");
        Assert(summary.Contains("directories_scanned=42 unreadable=3 "), $"unreadable stays next to directories_scanned: {summary}");
        Assert(summary.Contains("bytes=1"), "summary includes root size");
        Assert(!output.ToString().Contains("Directories ("), "summary-only output");
    }
}
