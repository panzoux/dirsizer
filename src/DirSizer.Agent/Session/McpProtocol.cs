using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace DirSizer.Agent;

// A Model Context Protocol server with tools only, over the same session as serve. Version 2026-07-28 has no
// handshake: every request names its version. Earlier versions start with initialize. Requests run one at a time,
// so a cancellation is read only after the request it names has been answered, and is ignored.
internal sealed class McpProtocol(AgentSession session, string root)
{
    internal const string Version = "2026-07-28";
    // Newest first. 2025-03-26 is left out because it requires support for batches.
    private static readonly string[] HandshakeVersions = ["2025-11-25", "2025-06-18", "2024-11-05"];

    private const string VersionKey = "io.modelcontextprotocol/protocolVersion";
    private const string CapabilitiesKey = "io.modelcontextprotocol/clientCapabilities";
    private const string ServerInfoKey = "io.modelcontextprotocol/serverInfo";
    private const int ListLifetimeMs = 60 * 60 * 1000;

    private const int ParseError = -32700;
    private const int InvalidRequest = -32600;
    private const int MethodNotFound = -32601;
    private const int InvalidParams = -32602;
    private const int UnsupportedVersion = -32022;

    private const string Instructions =
        "Use find_files to find files by name and project_map to see where files are, instead of listing directories. "
        + "Paths are relative to the root and use '/'.";

    private const string UnderSchema =
        """{"type":"string","default":".","description":"Directory to search, relative to the root. Not absolute, no '..'."}""";
    private const string LimitSchema = """{"type":"integer","minimum":1,"maximum":200,"default":30}""";
    private const string FreshSchema =
        """{"type":"boolean","default":false,"description":"Scan the disk again. Needed only after a result with upToDate false."}""";
    private const string NoArguments = """{"type":"object","additionalProperties":false}""";
    private const string ReadOnly = """{"readOnlyHint":true,"openWorldHint":false}""";

    // Relaxed escaping keeps Japanese names readable, and short, in the text that a model sees.
    private static readonly JsonWriterOptions WriterOptions = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static readonly AgentJsonContext TextContext = new(new JsonSerializerOptions(AgentJsonContext.Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    });

    private bool _initialized;

    internal LineReply Handle(InputLine line)
    {
        if (line.TooLong)
            return new LineReply(Error(null, InvalidRequest, "The message is too long."));

        Call call;
        try
        {
            _ = SessionProtocol.Utf8.GetCharCount(line.Bytes.Span);
            using JsonDocument document = JsonDocument.Parse(line.Bytes);
            call = Read(document.RootElement);
        }
        // JsonElement reports an unpaired surrogate as InvalidOperationException.
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException or InvalidOperationException)
        {
            return new LineReply(Error(null, ParseError, "The message is not valid JSON."));
        }

        if (call.Request is not Request request)
            return new LineReply(call.Reply);

        Response response = session.Execute(request);
        string text = response is SessionStatusResponse status
            ? JsonSerializer.Serialize(status, SessionJsonContext.Default.SessionStatusResponse)
            : JsonSerializer.Serialize(ResponseLimit.Apply(response), TextContext.Response);
        // A partial result is still a result.
        return new LineReply(ToolResult(call.Id, call.Modern, text, isError: response.Code is 1 or 2),
            Searched: request.Op is "find" or "map");
    }

    // Either a finished reply, or a request to run. Neither for a message that must not be answered.
    private readonly record struct Call(byte[]? Reply, Request? Request = null, JsonElement Id = default, bool Modern = false);

    private Call Read(JsonElement message)
    {
        if (message.ValueKind != JsonValueKind.Object)
            return new Call(Error(null, InvalidRequest, "A message must be one JSON-RPC object."));

        JsonElement? id = null;
        if (message.TryGetProperty("id", out JsonElement idValue))
        {
            if (idValue.ValueKind != JsonValueKind.String
                && !(idValue.ValueKind == JsonValueKind.Number && idValue.TryGetInt64(out _)))
                return new Call(Error(null, InvalidRequest, "An id must be a string or an integer."));
            id = idValue.Clone();
        }

        if (!message.TryGetProperty("jsonrpc", out JsonElement rpc) || ReadText(rpc) != "2.0")
            return new Call(Error(id, InvalidRequest, "jsonrpc must be \"2.0\"."));
        // Notifications are never answered, and this server sends no requests that a client could answer.
        bool hasMethod = message.TryGetProperty("method", out JsonElement methodValue);
        if (id is not JsonElement requestId || (!hasMethod && (message.TryGetProperty("result", out _) || message.TryGetProperty("error", out _))))
            return default;
        if (ReadText(methodValue) is not string method)
            return new Call(Error(id, InvalidRequest, "The method is missing."));

        bool hasParameters = message.TryGetProperty("params", out JsonElement parameters);
        if (hasParameters && parameters.ValueKind != JsonValueKind.Object)
            return new Call(Error(id, InvalidParams, "params must be an object."));

        if (method == "initialize")
            return new Call(Initialize(requestId, parameters));

        bool modern = false;
        if (Find(parameters, "_meta") is JsonElement meta && Find(meta, VersionKey) is JsonElement version)
        {
            if (ReadText(version) is not string requested)
                return new Call(Error(id, InvalidParams, $"{VersionKey} must be a string."));
            if (requested != Version)
                return new Call(Error(id, UnsupportedVersion, "Unsupported protocol version", requested));
            if (Find(meta, CapabilitiesKey) is not { ValueKind: JsonValueKind.Object })
                return new Call(Error(id, InvalidParams, $"_meta requires {CapabilitiesKey}."));
            modern = true;
        }
        else if (method == "ping")
        {
            return new Call(Result(requestId, modern: false, static _ => { }));
        }
        else if (!_initialized)
        {
            return new Call(Error(id, InvalidParams,
                $"_meta requires {VersionKey} ({Version}). Clients of earlier versions must send initialize first."));
        }

        return method switch
        {
            "server/discover" when modern => new Call(Discover(requestId)),
            "tools/list" when Find(parameters, "cursor") is not null => new Call(Error(id, InvalidParams, "Unknown cursor.")),
            "tools/list" => new Call(ListTools(requestId, modern)),
            "tools/call" => ReadToolCall(requestId, modern, parameters),
            _ => new Call(Error(id, MethodNotFound, "Method not found."))
        };
    }

    private byte[] Initialize(JsonElement id, JsonElement parameters)
    {
        if ((Find(parameters, "protocolVersion") is JsonElement value ? ReadText(value) : null) is not string requested)
            return Error(id, InvalidParams, "protocolVersion must be a string.");

        // An older version is the likeliest one that a client asking for an unknown version also supports.
        string chosen = HandshakeVersions[^1];
        foreach (string version in HandshakeVersions)
        {
            if (string.CompareOrdinal(version, requested) > 0) continue;
            chosen = version;
            break;
        }
        _initialized = true;
        return Result(id, modern: false, writer =>
        {
            writer.WriteString("protocolVersion", chosen);
            WriteCapabilities(writer);
            writer.WritePropertyName("serverInfo");
            WriteServerInfo(writer);
            writer.WriteString("instructions", Instructions);
        });
    }

    private static byte[] Discover(JsonElement id) => Result(id, modern: true, static writer =>
    {
        writer.WriteStartArray("supportedVersions");
        writer.WriteStringValue(Version);
        writer.WriteEndArray();
        WriteCapabilities(writer);
        writer.WriteString("instructions", Instructions);
        WriteLifetime(writer);
    });

    private byte[] ListTools(JsonElement id, bool modern) => Result(id, modern, writer =>
    {
        writer.WriteStartArray("tools");
        WriteTool(writer, "find_files", "Find files by name",
            $"Find files by name glob under {root}. Faster than a directory listing or a shell search. Returns path and bytes, "
            + "sorted by path. matched is the total; truncated means that limit cut the list. excluded counts entries not "
            + "searched (.gitignore matches and .git, bin, obj, node_modules, artifacts, dist): when it is not 0, no match "
            + "does not prove that a file is absent.",
            """{"type":"object","properties":{"name":{"type":"string","description":"File name glob without a path, for example *.cs or *config*. Case-insensitive."},"pathFilter":{"type":"string","description":"Glob on the path relative to the root, for example src/**/*.cs"},"under":"""
            + UnderSchema + ",\"limit\":" + LimitSchema + ",\"fresh\":" + FreshSchema
            + """},"required":["name"],"additionalProperties":false}""");
        WriteTool(writer, "project_map", "Map directories",
            $"List the directories under {root} with the number and total bytes of the files directly in each. Use it to learn "
            + "the layout of a project. excluded has the same meaning as in find_files.",
            """{"type":"object","properties":{"under":""" + UnderSchema
            + ""","depth":{"type":"integer","minimum":1,"maximum":8,"default":2},"limit":""" + LimitSchema
            + ",\"fresh\":" + FreshSchema + """},"additionalProperties":false}""");
        WriteTool(writer, "cache_status", "Show the index state", "Show whether an index is held in memory, and its size.", NoArguments);
        WriteTool(writer, "release_cache", "Free the index", "Free the memory of the index. The next search builds it again.", NoArguments);
        writer.WriteEndArray();
        if (modern) WriteLifetime(writer);
    });

    private static Call ReadToolCall(JsonElement id, bool modern, JsonElement parameters)
    {
        string? name = Find(parameters, "name") is JsonElement value ? ReadText(value) : null;
        string? op = name switch
        {
            "find_files" => "find",
            "project_map" => "map",
            "cache_status" => "status",
            "release_cache" => "release",
            _ => null
        };
        if (op is null)
            return new Call(Error(id, InvalidParams, $"Unknown tool: {name}"));

        try
        {
            return new Call(null, RequestJsonConverter.Parse(Find(parameters, "arguments"), op), id, modern);
        }
        catch (JsonException ex)
        {
            // Reported as a tool result, so that the model can correct its arguments.
            return new Call(ToolResult(id, modern, $"Invalid arguments. {ex.Message}", isError: true));
        }
    }

    private static byte[] ToolResult(JsonElement id, bool modern, string text, bool isError) => Result(id, modern, writer =>
    {
        writer.WriteStartArray("content");
        writer.WriteStartObject();
        writer.WriteString("type", "text");
        writer.WriteString("text", text);
        writer.WriteEndObject();
        writer.WriteEndArray();
        writer.WriteBoolean("isError", isError);
    });

    private static byte[] Result(JsonElement id, bool modern, Action<Utf8JsonWriter> writeFields) => Write(id, writer =>
    {
        writer.WriteStartObject("result");
        if (modern)
        {
            writer.WriteString("resultType", "complete");
            writer.WriteStartObject("_meta");
            writer.WritePropertyName(ServerInfoKey);
            WriteServerInfo(writer);
            writer.WriteEndObject();
        }
        writeFields(writer);
        writer.WriteEndObject();
    });

    private static byte[] Error(JsonElement? id, int code, string message, string? unsupportedVersion = null) => Write(id, writer =>
    {
        writer.WriteStartObject("error");
        writer.WriteNumber("code", code);
        writer.WriteString("message", message);
        if (unsupportedVersion is not null)
        {
            writer.WriteStartObject("data");
            writer.WriteStartArray("supported");
            writer.WriteStringValue(Version);
            writer.WriteEndArray();
            writer.WriteString("requested", unsupportedVersion);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    });

    private static byte[] Write(JsonElement? id, Action<Utf8JsonWriter> writeBody)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream, WriterOptions))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            if (id is JsonElement known)
            {
                writer.WritePropertyName("id");
                known.WriteTo(writer);
            }
            writeBody(writer);
            writer.WriteEndObject();
        }
        return stream.ToArray();
    }

    private static void WriteTool(Utf8JsonWriter writer, string name, string title, string description, string inputSchema)
    {
        writer.WriteStartObject();
        writer.WriteString("name", name);
        writer.WriteString("title", title);
        writer.WriteString("description", description);
        writer.WritePropertyName("inputSchema");
        writer.WriteRawValue(inputSchema);
        writer.WritePropertyName("annotations");
        writer.WriteRawValue(ReadOnly);
        writer.WriteEndObject();
    }

    private static void WriteCapabilities(Utf8JsonWriter writer)
    {
        writer.WriteStartObject("capabilities");
        writer.WriteStartObject("tools");
        writer.WriteEndObject();
        writer.WriteEndObject();
    }

    private static void WriteServerInfo(Utf8JsonWriter writer)
    {
        writer.WriteStartObject();
        writer.WriteString("name", "dirsizer-agent");
        writer.WriteString("version", typeof(McpProtocol).Assembly.GetName().Version?.ToString(3) ?? "0.0.0");
        writer.WriteEndObject();
    }

    // Private: the descriptions name the local root.
    private static void WriteLifetime(Utf8JsonWriter writer)
    {
        writer.WriteNumber("ttlMs", ListLifetimeMs);
        writer.WriteString("cacheScope", "private");
    }

    private static JsonElement? Find(JsonElement parent, string name) =>
        parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out JsonElement value) ? value : null;

    private static string? ReadText(JsonElement value) => value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
