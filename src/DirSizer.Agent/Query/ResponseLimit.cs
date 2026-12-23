using System.Text.Json;

namespace DirSizer.Agent;

internal static class ResponseLimit
{
    internal const int MaxResponseBytes = 256 * 1024;

    // Call after any worker/session metadata decoration. The LF is included in the wire budget.
    internal static Response Apply(Response response) =>
        KeepPrefix(response, response.Items.Length, EncodedLength, WithPrefix);

    internal static UsageResponse Apply(UsageResponse response) =>
        KeepPrefix(response, response.Items.Length, EncodedLength, WithPrefix);

    private static T KeepPrefix<T>(T response, int count, Func<T, int> encodedLength, Func<T, int, T> withPrefix)
    {
        if (encodedLength(response) <= MaxResponseBytes) return response;
        int low = 0;
        int high = count;
        while (low < high)
        {
            int mid = low + (high - low + 1) / 2;
            T candidate = withPrefix(response, mid);
            if (encodedLength(candidate) <= MaxResponseBytes) low = mid;
            else high = mid - 1;
        }
        return withPrefix(response, low);
    }

    internal static int EncodedLength(Response response) =>
        checked(JsonSerializer.SerializeToUtf8Bytes(response, AgentJsonContext.Default.Response).Length + 1);

    internal static int EncodedLength(UsageResponse response) =>
        checked(JsonSerializer.SerializeToUtf8Bytes(response, AgentJsonContext.Default.UsageResponse).Length + 1);

    private static Response WithPrefix(Response response, int count)
    {
        ResponseItem[] items = new ResponseItem[count];
        Array.Copy(response.Items, items, count);
        return response with { Items = items, Truncated = response.Truncated || count < response.Items.Length };
    }

    private static UsageResponse WithPrefix(UsageResponse response, int count) =>
        response with { Items = response.Items[..count] };
}
