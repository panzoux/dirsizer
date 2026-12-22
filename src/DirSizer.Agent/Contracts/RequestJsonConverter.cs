using System.Text.Json;
using System.Text.Json.Serialization;

namespace DirSizer.Agent;

internal sealed class RequestJsonConverter : JsonConverter<Request>
{
    public override bool HandleNull => true;

    public override Request Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using JsonDocument document = JsonDocument.ParseValue(ref reader);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new JsonException("A request must be an object.");

        var request = new Request("");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            string field = property.Name;
            if (!seen.Add(field))
                throw new JsonException("A request field was repeated.");

            JsonElement value = property.Value;
            request = field switch
            {
                "op" => request with { Op = ReadString(value) },
                "name" => request with { Name = ReadString(value) },
                "pathFilter" => request with { PathFilter = ReadString(value) },
                "under" => request with { Under = ReadString(value) },
                "limit" => request with { Limit = ReadInt(value) },
                "depth" => request with { Depth = ReadInt(value) },
                "fresh" when value.ValueKind is JsonValueKind.True or JsonValueKind.False =>
                    request with { Fresh = value.GetBoolean() },
                _ => throw new JsonException("Unknown request field or invalid field type.")
            };
        }

        if (request.Op is not ("find" or "map" or "status" or "release"))
            throw new JsonException("Unknown or missing operation.");

        foreach (string field in seen)
        {
            bool allowed = field == "op" || (request.Op switch
            {
                "find" => field is "name" or "pathFilter" or "under" or "limit" or "fresh",
                "map" => field is "under" or "limit" or "depth" or "fresh",
                _ => false
            });
            if (!allowed)
                throw new JsonException("A request field is invalid for this operation.");
        }

        if (!RequestValidation.TryNormalize(request, out Request normalized))
            throw new JsonException("Invalid request value.");
        return normalized;
    }

    public override void Write(Utf8JsonWriter writer, Request value, JsonSerializerOptions options)
    {
        if (value is null || value.Op is not ("find" or "map" or "status" or "release"))
            throw new JsonException("Unknown or missing operation.");

        writer.WriteStartObject();
        writer.WriteString("op", value.Op);
        switch (value.Op)
        {
            case "find":
                writer.WriteString("name", value.Name);
                if (value.PathFilter is not null)
                    writer.WriteString("pathFilter", value.PathFilter);
                break;
            case "map":
                writer.WriteNumber("depth", value.Depth);
                break;
        }

        if (value.Op is "find" or "map")
        {
            writer.WriteString("under", value.Under);
            writer.WriteNumber("limit", value.Limit);
            if (value.Fresh)
                writer.WriteBoolean("fresh", true);
        }

        writer.WriteEndObject();
    }

    private static string ReadString(JsonElement value) => value.ValueKind == JsonValueKind.String
        ? value.GetString()!
        : throw new JsonException("Expected a string.");

    private static int ReadInt(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number)
            ? number
            : throw new JsonException("Expected an integer.");
}
