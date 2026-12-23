namespace DirSizer.Agent;

internal static class QuerySelfTests
{
    internal static void Run()
    {
        CheckCases();
        CheckOrderIndependence();
        CheckBestTwoHundred();
        CheckTiesAndUnder();
        CheckExclusions();
        CheckByteLimit();
        CheckOverflowAndFailure();
    }

    private static void CheckCases()
    {
        Entry[] entries = FixtureEntries(false);
        Request[] requests =
        [
            new("find", "*.CS", Under: "src", Limit: 2),
            new("find", "*.cs", "src/**/*.cs"),
            new("map", Depth: 1),
            new("map", Under: "src", Depth: 2),
            new("find", "*.cs"),
            new("find", "*.dll")
        ];
        string[][] paths =
        [
            ["src/A.cs", "src/b.cs"],
            ["src/A.cs", "src/b.cs", "src/sub/日本.cs"],
            ["empty", "src", "src2"],
            ["src/sub", "src/sub/deep"],
            ["src/A.cs", "src/b.cs", "src/sub/日本.cs", "src2/Z.cs"],
            []
        ];
        long[] matched = [3, 3, 3, 2, 4, 0];
        long[][] bytes = [[0, 2], [0, 2, 5], [0, 2, 1], [5, 4], [0, 2, 5, 1], []];
        long[][] files = [[], [], [0, 2, 1], [1, 1], [], []];
        for (int i = 0; i < requests.Length; i++)
        {
            Response response = Execute(requests[i], entries);
            bool expectedTruncated = i == 0;
            Check(response.Code == 0 && response.Matched == matched[i] && response.Skipped == 0 && response.Truncated == expectedTruncated, $"case {i + 1} summary");
            Check(response.Items.Length == paths[i].Length, $"case {i + 1} count");
            for (int j = 0; j < paths[i].Length; j++)
            {
                Check(response.Items[j].Path == paths[i][j] && response.Items[j].Bytes == bytes[i][j], $"case {i + 1} item {j}");
                if (files[i].Length != 0) Check(response.Items[j].Files == files[i][j], $"case {i + 1} direct files {j}");
            }
        }
    }

    private static void CheckOrderIndependence()
    {
        Entry[] forward = FixtureEntries(false);
        Entry[] reversed = FixtureEntries(true);
        Request[] requests = [new("find", "*.cs"), new("find", "*.cs", "src/**/*.cs"), new("map", Depth: 2), new("map", Under: "src", Depth: 2)];
        for (int i = 0; i < requests.Length; i++)
            Check(SameItems(Execute(requests[i], forward).Items, Execute(requests[i], reversed).Items), $"sibling order {i}");
    }

    private static void CheckBestTwoHundred()
    {
        Entry[] entries = new Entry[250];
        for (int i = 0; i < entries.Length; i++) entries[i] = new Entry($"f{249 - i:000}.cs", false, 249 - i);
        Response response = Execute(new Request("find", "*.cs", Limit: 200), entries);
        Check(response.Code == 0 && response.Matched == 250 && response.Truncated && response.Items.Length == 200, "limit 200 summary");
        for (int i = 0; i < response.Items.Length; i++) Check(response.Items[i].Path == $"f{i:000}.cs", "limit 200 lexical prefix");
    }

    private static void CheckByteLimit()
    {
        Entry[] entries = new Entry[200];
        string longComponent = new('日', 1200);
        for (int i = 0; i < entries.Length; i++) entries[i] = new Entry($"{i:000}-{longComponent}.cs", false, 1);
        Response raw = Execute(new Request("find", "*.cs", Limit: 200), entries);
        Response response = ResponseLimit.Apply(raw);
        Check(response.Matched == 200 && response.Truncated && response.Items.Length is > 0 and < 200, "large Japanese response truncated");
        Check(ResponseLimit.EncodedLength(response) <= ResponseLimit.MaxResponseBytes, "response byte maximum includes LF");
        Response tooLong = response with { Items = raw.Items[..(response.Items.Length + 1)], Truncated = true };
        Check(ResponseLimit.EncodedLength(tooLong) > ResponseLimit.MaxResponseBytes, "longest fitting prefix");
    }

    private static void CheckTiesAndUnder()
    {
        Response ties = Execute(new Request("find", "*.cs", Limit: 2),
        [new("a.cs", false, 1), new("A.cs", false, 2), new("B.cs", false, 3)]);
        Check(ties.Items.Length == 2 && ties.Items[0].Path == "A.cs" && ties.Items[1].Path == "a.cs", "ordinal tie order");

        Response map = Execute(new Request("map", Under: "src", Depth: 1),
        [new("src", true, 0), new("src/sub", true, 0), new("src/sub/a", false, 3), new("src/Sub", true, 0), new("src/Sub/b", false, 4)]);
        Check(map.Items.Length == 2 && map.Items[0].Path == "src/Sub" && map.Items[0].Files == 1 && map.Items[0].Bytes == 4
            && map.Items[1].Path == "src/sub" && map.Items[1].Files == 1 && map.Items[1].Bytes == 3, "ordinal map keys and tie order");

        Response absentFind = Execute(new Request("find", "*.cs", Under: "missing"), FixtureEntries(false));
        Response boundaryFind = Execute(new Request("find", "*.cs", Under: "src"), FixtureEntries(false));
        Response absentMap = Execute(new Request("map", Under: "missing", Depth: 2), FixtureEntries(false));
        Check(absentFind.Code == 0 && absentFind.Matched == 0 && absentFind.Items.Length == 0, "missing find under");
        Check(boundaryFind.Matched == 3, "under segment boundary excludes src2");
        Check(absentMap.Code == 0 && absentMap.Matched == 0 && absentMap.Items.Length == 0, "missing map under");
    }

    private static void CheckExclusions()
    {
        Entry[] entries = [new("bin", true, 0, Excluded: true), new("src", true, 0), new("src/obj", true, 0, Excluded: true),
            new("src2", true, 0), new("src2/bin", true, 0, Excluded: true),
            new("src2/a.log", false, 1, Excluded: true)];
        (string Under, long Excluded, string? Notice)[] cases =
        [
            (".", 4, null), ("SRC", 1, null), ("src/obj", 0, "under_excluded"), ("BIN/debug", 0, "under_excluded"),
            ("bi", 0, "under_not_found"), ("src2", 2, null), ("src2/a.log", 0, "under_not_found"), ("src/missing", 0, "under_not_found")
        ];
        foreach (var (under, excluded, notice) in cases)
            foreach (Request request in new[] { new Request("find", "*", Under: under), new Request("map", Under: under) })
            {
                Response response = Execute(request, entries);
                Check(response.Code == 0 && response.Excluded == excluded && response.Notice == notice,
                    $"{request.Op} exclusions under {under}");
            }
        Check(Execute(new Request("find", "*"), entries).Matched == 0, "find omits excluded files");
        Response map = Execute(new Request("map"), entries);
        Check(map.Items[1].Files == 0, "map does not count excluded files");
        Check(map.Matched == 2 && map.Items is [{ Path: "src" }, { Path: "src2" }], "map omits excluded directories");
        Response partial = QueryFactory.Create(new Request("find", "*", Under: "denied/x")).Finish(new ScanReport(1, null));
        Check(partial.Code == 3 && partial.Notice is null, "an incomplete scan does not claim that under is missing");
    }

    private static void CheckOverflowAndFailure()
    {
        Response map = Execute(new Request("map", Under: "src", Depth: 1),
        [new("src/sub", true, 0), new("src/sub/a", false, long.MaxValue), new("src/sub/b", false, 2)]);
        Check(map.Code == 1 && map.Source == "none" && map.Reason == "worker_error", "map reports byte overflow");
        Response partial = QueryFactory.Create(new Request("find", "*")).Finish(new ScanReport(1, null));
        Check(partial.Code == 3 && partial.Skipped == 1 && partial.Reason == "partial", "partial response");
        Response invalid = QueryFactory.Create(new Request("map")).Finish(new ScanReport(0, "invalid_request"));
        Response unreadable = QueryFactory.Create(new Request("map")).Finish(new ScanReport(0, "root_unreadable"));
        Response worker = QueryFactory.Create(new Request("map")).Finish(new ScanReport(0, "worker_error"));
        Check(invalid.Code == 2 && invalid.Source == "none" && invalid.Reason == "invalid_request", "invalid request response");
        Check(unreadable.Code == 1 && unreadable.Reason == "root_unreadable", "root failure response");
        Check(worker.Code == 1 && worker.Reason == "worker_error", "worker failure response");
    }

    private static Response Execute(Request request, Entry[] entries)
    {
        IQuery query = QueryFactory.Create(request);
        for (int i = 0; i < entries.Length; i++) query.Accept(entries[i]);
        return query.Finish(new ScanReport(0, null));
    }

    private static bool SameItems(ResponseItem[] left, ResponseItem[] right)
    {
        if (left.Length != right.Length) return false;
        for (int i = 0; i < left.Length; i++)
            if (left[i].Path != right[i].Path || left[i].Bytes != right[i].Bytes || left[i].Files != right[i].Files) return false;
        return true;
    }

    private static Entry[] FixtureEntries(bool reverse)
    {
        Entry[] normal =
        [
            new("empty", true, 0), new("src", true, 0), new("src/A.cs", false, 0), new("src/b.cs", false, 2),
            new("src/sub", true, 0), new("src/sub/日本.cs", false, 5), new("src/sub/deep", true, 0),
            new("src/sub/deep/x.txt", false, 4), new("src2", true, 0), new("src2/Z.cs", false, 1)
        ];
        if (!reverse) return normal;
        return
        [
            new("src2", true, 0), new("src2/Z.cs", false, 1), new("empty", true, 0), new("src", true, 0),
            new("src/sub", true, 0), new("src/sub/deep", true, 0), new("src/sub/deep/x.txt", false, 4),
            new("src/sub/日本.cs", false, 5), new("src/b.cs", false, 2), new("src/A.cs", false, 0)
        ];
    }

    private static void Check(bool passed, string name)
    {
        if (!passed) throw new InvalidOperationException($"Query self-test failed ({name}).");
    }
}
