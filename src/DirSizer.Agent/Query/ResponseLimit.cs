using System.Text.Json;

namespace DirSizer.Agent;

internal static class ResponseLimit
{
    internal const int MaxResponseBytes = 256 * 1024;

    // Call after any worker/session metadata decoration. The LF is included in the wire budget.
    internal static Response Apply(Response response)
    {
        Response current = response;
        if (EncodedLength(current) <= MaxResponseBytes) return current;
        int low = 0;
        int high = current.Items.Length;
        while (low < high)
        {
            int mid = low + (high - low + 1) / 2;
            Response candidate = WithPrefix(response, mid);
            if (EncodedLength(candidate) <= MaxResponseBytes) low = mid;
            else high = mid - 1;
        }
        return WithPrefix(response, low);
    }

    internal static int EncodedLength(Response response) =>
        checked(JsonSerializer.SerializeToUtf8Bytes(response, AgentJsonContext.Default.Response).Length + 1);

    private static Response WithPrefix(Response response, int count)
    {
        ResponseItem[] items = new ResponseItem[count];
        Array.Copy(response.Items, items, count);
        return response with { Items = items, Truncated = response.Truncated || count < response.Items.Length };
    }
}
