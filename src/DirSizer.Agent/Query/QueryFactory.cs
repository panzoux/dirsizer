namespace DirSizer.Agent;

internal static class QueryFactory
{
    internal static IQuery Create(Request request) => request.Op switch
    {
        "find" => new FindQuery(request),
        "map" => new MapQuery(request),
        _ => throw new ArgumentException("Only find and map requests have queries.", nameof(request))
    };
}
