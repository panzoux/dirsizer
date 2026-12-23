using System.Text.Json.Serialization;

namespace DirSizer.Agent;

internal record Response
{
    public int V { get; init; } = 1;
    public int Code { get; init; }
    public ResponseItem[] Items { get; init; } = [];
    public long Matched { get; init; }
    public bool Truncated { get; init; }
    public int Skipped { get; init; }
    public long Excluded { get; init; }
    public string Source { get; init; } = "scan";
    public long Generation { get; init; }
    public long AgeMs { get; init; }
    public string? Reason { get; init; }
    public string? Notice { get; init; }

    internal static Response Failure(int code, string reason) =>
        new() { Code = code, Source = "none", Reason = reason };
}

internal sealed record ResponseItem(
    string Path,
    long Bytes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Files = null);
