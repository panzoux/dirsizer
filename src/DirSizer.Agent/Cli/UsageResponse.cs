namespace DirSizer.Agent;

internal sealed record UsageResponse
{
    public int V => 1;
    public int Code { get; init; }
    public UsageItem[] Items { get; init; } = [];
    public long Matched { get; init; }
    public bool Truncated => Matched > Items.Length;
    public int Skipped { get; init; }
    public string Source => Code is 0 or 3 ? "scan" : "none";
    public long Generation => 0;
    public long AgeMs => 0;
    public string? Reason { get; init; }
    public UsageTotals? Totals { get; init; }
    public long SkippedReparse { get; init; }
    public string Sort { get; init; } = "allocated";

    internal static UsageResponse FromResult(UsageResult result) => new()
    {
        Code = result.Code,
        Items = result.Items,
        Matched = result.Matched,
        Skipped = result.Skipped,
        Reason = result.Reason,
        Totals = result.Totals,
        SkippedReparse = result.SkippedReparse,
        Sort = result.Sort == UsageSort.Logical ? "logical" : "allocated"
    };
}
