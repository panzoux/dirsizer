using System.Globalization;

namespace DirSizer.Agent;

internal static class CacheSelfTests
{
    private const long BlockBytes = 64 + 256 * 48;

    internal static void Run()
    {
        CheckIndexBudget();
        CheckBudgetFallback();
        CheckReplay();
        CheckUnderAndExclusions();
        CheckIncompleteQueries();
        CheckCancellation();
        CheckTransportResponse();
    }

    private static void CheckIndexBudget()
    {
        var tooSmall = new EntryIndex(BlockBytes + 39);
        Check(!tooSmall.TryAdd(new Entry("a", false, 0)) && tooSmall.Bytes == 0, "no first block on rejection");

        var entries = new Entry[257];
        for (int i = 0; i < entries.Length - 1; i++)
            entries[i] = new Entry(i.ToString("D4", CultureInfo.InvariantCulture), false, i);
        // This name has five UTF-16 code units and its string charge rounds up to 48 bytes.
        entries[^1] = new Entry("日本𠮷野", false, 0);
        const long firstFullBlock = BlockBytes + 256 * 40;
        const long fullBudget = firstFullBlock + BlockBytes + 48;

        for (int shortfall = 0; shortfall <= 1; shortfall++)
        {
            var index = new EntryIndex(fullBudget - shortfall);
            for (int i = 0; i < entries.Length - 1; i++)
                Check(index.TryAdd(entries[i]), "a four-code-unit path fits in the first block");
            Check(index.Bytes == firstFullBlock, "all reserved slots are charged once per block");
            Check(index.TryAdd(entries[^1]) == (shortfall == 0), "exact and one-byte-short second block budgets");
            Check(index.Bytes == (shortfall == 0 ? fullBudget : firstFullBlock), "rejection leaves the ledger unchanged");

            var replay = new List<Entry>();
            ScanReport scan = index.Visit(replay.Add, CancellationToken.None);
            Check(scan == default && replay.ToArray().AsSpan().SequenceEqual(entries.AsSpan(0, entries.Length - shortfall)),
                "index replays populated slots in scan order");
        }
    }

    private static void CheckBudgetFallback()
    {
        var source = new FakeSource([new("a.cs", false, 0), new("b.txt", false, 1), new("c.cs", false, 2)]);
        var worker = new WorkerEngine(source);
        var request = new Request("find", "*.cs");
        WorkerReply fallback = worker.Execute(request, retain: true, BlockBytes + 40 + 48 - 1, CancellationToken.None);
        Check(!fallback.Retained && fallback.IndexBytes == 0 && fallback.Result.Code == 0
            && fallback.Result.Source == "scan" && fallback.Result.Reason == "budget" && fallback.Result.Matched == 2
            && fallback.Result.Items.AsSpan().SequenceEqual(new ResponseItem[] { new("a.cs", 0), new("c.cs", 2) }),
            "budget rejection of an unselected path still returns the remaining matches");

        const long allThree = BlockBytes + 40 + 48 + 40;
        WorkerReply built = worker.Execute(request, retain: true, allThree, CancellationToken.None);
        Check(source.Visits == 2 && built.Retained && built.IndexBytes == allThree && built.Result.Source == "build"
            && built.Result.Matched == 2 && built.Result.Items.AsSpan().SequenceEqual(fallback.Result.Items),
            "precise budget retains all paths and returns the same matches");
    }

    private static void CheckReplay()
    {
        var source = new FakeSource([new("src", true, 0), new("src/A.cs", false, 0),
            new("Notes", true, 0), new("Notes/Guide.md", false, 5)]);
        var worker = new WorkerEngine(source);
        const long budget = 100_000;
        var narrowRequest = new Request("find", "*.cs", Under: "src");
        WorkerReply build = worker.Execute(narrowRequest, retain: true, budget, CancellationToken.None);
        Check(build.Retained && build.Result.Code == 0 && build.Result.Source == "build" && build.Result.Reason is null
            && build.Result.Generation == 0 && build.Result.AgeMs == 0 && build.Result.Matched == 1
            && build.Result.Items is [{ Path: "src/A.cs", Bytes: 0 }], "narrow first request builds a full index");

        source.Entries = [new("New.md", false, 7)];
        var findNotes = new Request("find", "*.md", PathFilter: "Notes/**/*.md");
        WorkerReply notes = worker.Execute(findNotes, retain: true, budget, CancellationToken.None);
        Check(notes.Retained && notes.IndexBytes == build.IndexBytes && notes.Result.Source == "hit"
            && notes.Result.Matched == 1 && notes.Result.Items is [{ Path: "Notes/Guide.md", Bytes: 5 }],
            "replay sees entries outside the first request and runs a different path filter");

        WorkerReply map = worker.Execute(new Request("map", Depth: 1), retain: true, budget, CancellationToken.None);
        Check(source.Visits == 1 && map.Retained && map.Result.Source == "hit" && map.Result.Matched == 2
            && map.Result.Items.AsSpan().SequenceEqual(new ResponseItem[] { new("Notes", 5, 1), new("src", 0, 1) }),
            "replay preserves directory-first order for map and does not rescan");

        WorkerReply fresh = worker.Execute(new Request("find", "*.md", Fresh: true), retain: true, budget, CancellationToken.None);
        Check(source.Visits == 2 && fresh.Retained && fresh.Result.Source == "build" && fresh.Result.Matched == 1
            && fresh.Result.Items is [{ Path: "New.md", Bytes: 7 }], "fresh builds from the current source");

        source.Entries = [];
        WorkerReply uncached = worker.Execute(narrowRequest, retain: false, 0, CancellationToken.None);
        Check(source.Visits == 3 && !uncached.Retained && uncached.IndexBytes == 0 && uncached.Result.Source == "scan"
            && uncached.Result.Reason is null && uncached.Result.Matched == 0, "uncached request discards any prior index");

        WorkerReply empty = worker.Execute(narrowRequest, retain: true, 0, CancellationToken.None);
        WorkerReply emptyHit = worker.Execute(narrowRequest, retain: true, 0, CancellationToken.None);
        Check(source.Visits == 4 && empty.Retained && empty.IndexBytes == 0 && empty.Result.Source == "build"
            && emptyHit.Retained && emptyHit.IndexBytes == 0 && emptyHit.Result.Source == "hit",
            "a complete empty scan retains a valid zero-byte index");
    }

    private static void CheckUnderAndExclusions()
    {
        var source = new FakeSource([new("bin", true, 0, Excluded: true), new("src", true, 0),
            new("src/obj", true, 0, Excluded: true), new("src/A.cs", false, 1)]);
        var worker = new WorkerEngine(source);
        const long budget = 100_000;
        foreach (var (under, excluded, notice) in new (string, long, string?)[]
                 { (".", 2, null), ("src", 1, null), ("bin", 0, "under_excluded"), ("missing", 0, "under_not_found") })
        {
            var request = new Request("find", "*.cs", Under: under);
            Response scan = worker.Execute(request, retain: false, 0, CancellationToken.None).Result;
            Check(source.LastUnder == under, "an uncached scan passes under to the source");
            Response build = worker.Execute(request, retain: true, budget, CancellationToken.None).Result;
            Check(source.LastUnder == ".", "index construction visits the whole root");
            Response hit = worker.Execute(request, retain: true, budget, CancellationToken.None).Result;
            Check(hit.Source == "hit", "second retained request replays");
            foreach (Response response in new[] { scan, build, hit })
                Check(response.Code == 0 && response.Excluded == excluded && response.Notice == notice,
                    $"scan, build and hit agree on exclusions under {under}");
        }
        WorkerReply overBudget = worker.Execute(new Request("find", "*", Under: "missing", Fresh: true), retain: true, 0,
            CancellationToken.None);
        Check(overBudget.Result.Reason == "budget" && overBudget.Result.Notice == "under_not_found",
            "a budget reason does not hide the under notice");
    }

    private static void CheckIncompleteQueries()
    {
        var source = new FakeSource([new("a.cs", false, 4)]) { Report = new ScanReport(1, null) };
        var worker = new WorkerEngine(source);
        var request = new Request("find", "*.cs");
        const long budget = 100_000;
        WorkerReply partial = worker.Execute(request, retain: true, budget, CancellationToken.None);
        WorkerReply partialOnBudget = worker.Execute(request, retain: true, 0, CancellationToken.None);
        foreach (WorkerReply reply in new[] { partial, partialOnBudget })
            Check(!reply.Retained && reply.IndexBytes == 0 && reply.Result.Code == 3 && reply.Result.Source == "scan"
                && reply.Result.Reason == "partial" && reply.Result.Matched == 1 && reply.Result.Skipped == 1,
                "partial scan takes priority and does not retain");

        source.Report = new ScanReport(0, "root_unreadable");
        WorkerReply failed = worker.Execute(request, retain: true, 0, CancellationToken.None);
        Check(source.Visits == 3 && !failed.Retained && failed.IndexBytes == 0
            && failed.Result.Code == 1 && failed.Result.Source == "none" && failed.Result.Reason == "root_unreadable",
            "root failure takes priority and does not retain");

        source.Report = default;
        source.Entries = [new("src", true, 0), new("src/a.cs", false, long.MaxValue), new("src/b.cs", false, 1)];
        WorkerReply recovered = worker.Execute(request, retain: true, budget, CancellationToken.None);
        Check(source.Visits == 4 && recovered.Retained && recovered.Result.Source == "build", "worker rebuilds after failed scans");
        WorkerReply replayFailure = worker.Execute(new Request("map"), retain: true, budget, CancellationToken.None);
        Check(source.Visits == 4 && !replayFailure.Retained && replayFailure.IndexBytes == 0 && replayFailure.Result.Code == 1
            && replayFailure.Result.Source == "none" && replayFailure.Result.Reason == "worker_error",
            "a failed replay uses the fatal envelope and drops the index");
    }

    private static void CheckCancellation()
    {
        using var cancel = new CancellationTokenSource();
        var source = new FakeSource([new("a.cs", false, 1), new("b.cs", false, 2)]) { AfterEntry = cancel.Cancel };
        var worker = new WorkerEngine(source);
        var request = new Request("find", "*.cs");
        const long budget = 100_000;
        bool stopped = false;
        try
        {
            worker.Execute(request, retain: true, budget, cancel.Token);
        }
        catch (OperationCanceledException ex) when (ex.CancellationToken == cancel.Token)
        {
            stopped = true;
        }
        Check(stopped && source.LastToken == cancel.Token, "cancellation reaches the entry source and aborts construction");

        source.AfterEntry = null;
        WorkerReply recovered = worker.Execute(request, retain: true, budget, CancellationToken.None);
        Check(source.Visits == 2 && recovered.Retained && recovered.Result.Source == "build" && recovered.Result.Matched == 2,
            "canceled construction leaves no index to replay");
    }

    private static void CheckTransportResponse()
    {
        string component = new('日', 220);
        var entries = new Entry[128];
        for (int i = 0; i < entries.Length; i++)
            entries[i] = new Entry($"{component}/{component}/{i}.cs", false, 1);

        var worker = new WorkerEngine(new FakeSource(entries));
        WorkerReply reply = worker.Execute(new Request("find", "*.cs", Limit: 200), retain: false, 0, CancellationToken.None);
        Check(reply.Result.Items.Length == entries.Length && !reply.Result.Truncated
            && ResponseLimit.EncodedLength(reply.Result) > ResponseLimit.MaxResponseBytes,
            "internal worker reply leaves the wire budget for the session parent");
    }

    private static void Check(bool passed, string description)
    {
        if (!passed)
            throw new InvalidOperationException($"Cache self-test failed ({description}).");
    }

    private sealed class FakeSource(Entry[] entries) : IEntrySource
    {
        internal Entry[] Entries { get; set; } = entries;
        internal ScanReport Report { get; set; }
        internal Action? AfterEntry { get; set; }
        internal CancellationToken LastToken { get; private set; }
        internal int Visits { get; private set; }
        internal string? LastUnder { get; private set; }

        public ScanReport Visit(Action<Entry> accept, CancellationToken stop, string under = ".")
        {
            Visits++;
            LastUnder = under;
            LastToken = stop;
            foreach (Entry entry in Entries)
            {
                accept(entry);
                AfterEntry?.Invoke();
            }
            return Report;
        }
    }
}
