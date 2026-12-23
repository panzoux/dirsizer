using System.Text.Json;

namespace DirSizer.Agent;

internal static class UsageContractSelfTests
{
    internal static void Run()
    {
        CheckCommandLine();
        CheckResponse();
        CheckByteLimit();
    }

    private static void CheckCommandLine()
    {
        Check(CommandLine.Parse(["usage"]) == new CliCommand(CommandKind.Usage,
            Usage: new UsageOptions(UsageSort.Allocated, Request.DefaultLimit)), "usage defaults");
        Check(CommandLine.Parse(["usage", "--sort", "logical", "--root", @"C:\repo name", "--limit", "1"])
            == new CliCommand(CommandKind.Usage, Root: @"C:\repo name", Usage: new UsageOptions(UsageSort.Logical, 1)),
            "usage options and minimum limit");
        Check(CommandLine.Parse(["usage", "--limit", "200", "--sort", "allocated"])
            == new CliCommand(CommandKind.Usage, Usage: new UsageOptions(UsageSort.Allocated, 200)), "maximum limit");

        string[][] invalid =
        [
            ["usage", "--sort"], ["usage", "--sort", ""], ["usage", "--sort=logical"], ["usage", "--sort", "LOGICAL"],
            ["usage", "--sort", "bytes"], ["usage", "--sort", "logical", "--sort", "allocated"],
            ["usage", "--limit", "0"], ["usage", "--limit", "201"], ["usage", "--limit", "1.5"],
            ["usage", "--limit", "1", "--limit", "1"], ["usage", "--root", ""], ["usage", "--root"],
            ["usage", "--root", ".", "--root", "other"], ["usage", "--under", "src"], ["usage", "--depth", "2"],
            ["usage", "--path-filter", "*"], ["usage", "--cache", "keep"], ["usage", "--fresh", "true"],
            ["find", "*", "--sort", "allocated"], ["map", "--sort", "logical"], ["serve", "--root", ".", "--sort", "logical"]
        ];
        foreach (string[] args in invalid)
            Check(CommandLine.Parse(args) is null, $"invalid CLI arguments ({string.Join(' ', args)})");
    }

    private static void CheckResponse()
    {
        var totals = new UsageTotals(5, 4_294_967_309, 8_192, 4_096, 1);
        var result = new UsageResult(UsageSort.Logical, [new("日本", 2, 4_294_967_297, 4_096, 4_096, 1)], totals,
            Matched: 3, Skipped: 2, SkippedReparse: 5, Code: 3, Reason: "partial");
        UsageResponse partial = UsageResponse.FromResult(result);
        using JsonDocument document = JsonDocument.Parse(JsonSerializer.Serialize(partial, AgentJsonContext.Default.UsageResponse));
        JsonElement root = document.RootElement;
        Check(root.GetProperty("v").GetInt32() == 1 && root.GetProperty("code").GetInt32() == 3
            && root.GetProperty("matched").GetInt64() == 3 && root.GetProperty("truncated").GetBoolean()
            && root.GetProperty("skipped").GetInt32() == 2 && root.GetProperty("source").GetString() == "scan"
            && root.GetProperty("generation").GetInt64() == 0 && root.GetProperty("ageMs").GetInt64() == 0
            && root.GetProperty("reason").GetString() == "partial" && root.GetProperty("skippedReparse").GetInt64() == 5
            && root.GetProperty("sort").GetString() == "logical", "usage envelope");

        JsonElement row = root.GetProperty("items")[0];
        Check(row.GetProperty("path").GetString() == "日本" && !row.TryGetProperty("bytes", out _), "usage row path");
        CheckMetrics(row, new UsageTotals(2, 4_294_967_297, 4_096, 4_096, 1));
        JsonElement jsonTotals = root.GetProperty("totals");
        Check(!jsonTotals.TryGetProperty("path", out _), "totals omit path");
        CheckMetrics(jsonTotals, totals);

        UsageResponse failure = UsageResponse.FromResult(UsageResult.Failure(UsageSort.Allocated, 1, "unsupported_volume"));
        using JsonDocument failed = JsonDocument.Parse(JsonSerializer.Serialize(failure, AgentJsonContext.Default.UsageResponse));
        root = failed.RootElement;
        Check(root.GetProperty("code").GetInt32() == 1 && root.GetProperty("reason").GetString() == "unsupported_volume"
            && root.GetProperty("source").GetString() == "none" && root.GetProperty("totals").ValueKind == JsonValueKind.Null
            && root.GetProperty("items").GetArrayLength() == 0 && root.GetProperty("matched").GetInt64() == 0
            && root.GetProperty("skipped").GetInt32() == 0 && root.GetProperty("skippedReparse").GetInt64() == 0
            && !root.GetProperty("truncated").GetBoolean() && root.GetProperty("sort").GetString() == "allocated",
            "fatal usage envelope");
    }

    private static void CheckMetrics(JsonElement value, UsageTotals expected)
    {
        Check(value.GetProperty("files").GetInt64() == expected.Files
            && value.GetProperty("logicalBytes").GetInt64() == expected.LogicalBytes
            && value.GetProperty("allocatedBytes").GetInt64() == expected.AllocatedBytes
            && value.GetProperty("sharedBytes").GetInt64() == expected.SharedBytes
            && value.GetProperty("singleLinkBytes").GetInt64() == expected.SingleLinkBytes
            && value.GetProperty("unknownFiles").GetInt64() == expected.UnknownFiles, "usage metrics");
    }

    private static void CheckByteLimit()
    {
        var items = new UsageItem[Request.MaxLimit];
        string longName = new('日', 251);
        for (int i = 0; i < items.Length; i++)
            items[i] = new UsageItem($"{i:000}-{longName}", 1, 1, items.Length - i, 0, 0);

        var totals = new UsageTotals(200, 200, 20_100, 0, 0);
        UsageResponse response = UsageResponse.FromResult(new UsageResult(UsageSort.Allocated, items, totals,
            Matched: 200, Skipped: 1, SkippedReparse: 2, Code: 3, Reason: "partial"));
        UsageResponse bounded = ResponseLimit.Apply(response);
        int count = bounded.Items.Length;
        Check(count > 0 && count < items.Length && bounded.Items.AsSpan().SequenceEqual(items.AsSpan(0, count)),
            "byte limit trims a sorted prefix");
        Check(!response.Truncated && bounded.Truncated && bounded.Matched == 200 && bounded.Totals == totals && bounded.Code == 3
            && bounded.Skipped == 1 && bounded.SkippedReparse == 2 && bounded.Reason == "partial"
            && ResponseLimit.EncodedLength(bounded) <= ResponseLimit.MaxResponseBytes, "bounded envelope and LF byte budget");
        UsageResponse longer = bounded with { Items = items[..(count + 1)] };
        Check(ResponseLimit.EncodedLength(longer) > ResponseLimit.MaxResponseBytes, "usage emits the longest fitting prefix");
    }

    private static void Check(bool passed, string description)
    {
        if (!passed)
            throw new InvalidOperationException($"Usage contract check failed ({description}).");
    }
}
