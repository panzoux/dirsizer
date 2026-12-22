using System.Text.Json.Serialization;

namespace DirSizer.Agent;

[JsonConverter(typeof(RequestJsonConverter))]
internal sealed record Request(
    string Op,
    string? Name = null,
    string? PathFilter = null,
    string Under = ".",
    int Limit = Request.DefaultLimit,
    int Depth = Request.DefaultDepth,
    bool Fresh = false)
{
    internal const int DefaultLimit = 30;
    internal const int MaxLimit = 200;
    internal const int DefaultDepth = 2;
    internal const int MaxDepth = 8;
}
