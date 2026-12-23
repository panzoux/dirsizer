using System.Text;
using System.Text.Json;

namespace DirSizer.Agent;

internal static class McpSelfTests
{
    private const string Meta =
        """ "_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28","io.modelcontextprotocol/clientCapabilities":{}} """;

    internal static void Run()
    {
        CheckCommandLine();
        CheckCurrentVersion();
        CheckHandshake();
        CheckTools();
        CheckMalformedMessages();
        CheckStream();
    }

    private static void CheckCommandLine()
    {
        Check(CommandLine.Parse(["mcp", "--root", "x"]) is { Kind: CommandKind.Mcp, Cache: "idle", IdleSeconds: 60, Gitignore: true },
            "mcp keeps an index for a while by default");
        Check(CommandLine.Parse(["mcp", "--root", "x", "--cache", "keep", "--budget-mib", "128"]) is { Cache: "keep", BudgetMiB: 128 },
            "mcp takes the serve options");
        Check(CommandLine.Parse(["mcp"]) is null && CommandLine.Parse(["mcp", "--root", "x", "--cache", "off", "--idle-sec", "9"]) is null
            && CommandLine.Parse(["mcp", "--root", "x", "--limit", "9"]) is null, "invalid mcp options");
        Check(CommandLine.Parse(["serve", "--root", "x"]) is { Kind: CommandKind.Serve, Cache: "off" }, "serve keeps its default");
    }

    private static void CheckCurrentVersion()
    {
        var server = new Server();
        JsonElement discover = server.Result("server/discover", Meta);
        Check(discover.GetProperty("resultType").GetString() == "complete"
            && discover.GetProperty("supportedVersions")[0].GetString() == McpProtocol.Version
            && discover.GetProperty("capabilities").GetProperty("tools").ValueKind == JsonValueKind.Object
            && discover.GetProperty("ttlMs").GetInt32() > 0 && discover.GetProperty("cacheScope").GetString() == "private"
            && discover.GetProperty("_meta").GetProperty("io.modelcontextprotocol/serverInfo").GetProperty("name").GetString()
                == "dirsizer-agent", "discover");

        Check(server.ErrorCode("tools/list", "") == -32602, "a request without a version is refused");
        Check(server.ErrorCode("tools/list", """ "_meta":{"io.modelcontextprotocol/protocolVersion":"2026-07-28"} """) == -32602,
            "client capabilities are required");
        JsonElement unsupported = server.Send("tools/list",
            """ "_meta":{"io.modelcontextprotocol/protocolVersion":"2099-01-01","io.modelcontextprotocol/clientCapabilities":{}} """)
            .GetProperty("error");
        Check(unsupported.GetProperty("code").GetInt32() == -32022
            && unsupported.GetProperty("data").GetProperty("supported")[0].GetString() == McpProtocol.Version
            && unsupported.GetProperty("data").GetProperty("requested").GetString() == "2099-01-01", "unsupported version");
        Check(server.ErrorCode("ping", Meta) == -32601 && server.ErrorCode("resources/list", Meta) == -32601, "unknown methods");

        JsonElement list = server.Result("tools/list", Meta);
        Check(list.GetProperty("ttlMs").GetInt32() > 0 && list.GetProperty("resultType").GetString() == "complete", "list lifetime");
        CheckToolList(list);
        Check(server.ErrorCode("tools/list", "\"cursor\":\"x\"," + Meta) == -32602, "unknown cursor");
    }

    private static void CheckHandshake()
    {
        foreach ((string requested, string expected) in new[]
        {
            ("2025-11-25", "2025-11-25"), ("2025-06-18", "2025-06-18"), ("2024-11-05", "2024-11-05"),
            ("2025-03-26", "2024-11-05"), ("2026-07-28", "2025-11-25"), ("2020-01-01", "2024-11-05")
        })
        {
            var server = new Server();
            Check(server.Result("ping", "").EnumerateObject().MoveNext() == false, "ping before initialize");
            JsonElement result = server.Result("initialize",
                $$""" "protocolVersion":"{{requested}}","capabilities":{},"clientInfo":{"name":"t","version":"1"} """);
            Check(result.GetProperty("protocolVersion").GetString() == expected
                && result.GetProperty("serverInfo").GetProperty("version").GetString()!.Length > 0
                && !result.TryGetProperty("resultType", out _), $"initialize {requested}");
            Check(server.Raw("""{"jsonrpc":"2.0","method":"notifications/initialized"}""") is null, "initialized is not answered");
            JsonElement list = server.Result("tools/list", " \"_meta\":{\"progressToken\":1} ");
            CheckToolList(list);
            Check(!list.TryGetProperty("ttlMs", out _), "earlier versions get no new fields");
        }
        Check(new Server().ErrorCode("initialize", "") == -32602, "initialize needs a version");
    }

    private static void CheckToolList(JsonElement list)
    {
        var names = new List<string>();
        foreach (JsonElement tool in list.GetProperty("tools").EnumerateArray())
        {
            names.Add(tool.GetProperty("name").GetString()!);
            JsonElement schema = tool.GetProperty("inputSchema");
            Check(schema.GetProperty("type").GetString() == "object" && !schema.GetProperty("additionalProperties").GetBoolean()
                && tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean(), "tool schema");
        }
        Check(string.Join(',', names) == "find_files,project_map,cache_status,release_cache", "tool names and order");
        Check(list.GetProperty("tools")[0].GetProperty("description").GetString()!.Contains(@"C:\日本 ""x"""), "the root is described");
    }

    private static void CheckTools()
    {
        var server = new Server();
        JsonElement found = server.Call("find_files",
            """{"name":"*.cs","pathFilter":"src/**","under":"src\\a","limit":5,"fresh":true}""", out string text);
        Check(!found.GetProperty("isError").GetBoolean() && server.Last == new Request("find", "*.cs", "src/**", "src/a", 5, Fresh: true),
            "find_files arguments");
        using (JsonDocument body = JsonDocument.Parse(text))
            Check(body.RootElement.GetProperty("items")[0].GetProperty("path").GetString() == "日本/A&B's.cs"
                && body.RootElement.GetProperty("matched").GetInt32() == 1, "the text is the search response");
        Check(text.Contains("日本/A&B's.cs"), "names are not escaped");

        server.Call("project_map", """{"depth":3}""", out _);
        Check(server.Last == new Request("map", Depth: 3), "project_map arguments");
        server.Call("project_map", null, out _);
        Check(server.Last == new Request("map"), "arguments are optional");

        server.Call("cache_status", "{}", out text);
        Check(text.Contains("\"cache\":\"off\"") && text.Contains("\"workerPid\":null"), "cache_status");
        Check(!server.Call("release_cache", null, out _).GetProperty("isError").GetBoolean(), "release_cache");

        server.Last = null;
        foreach ((string tool, string? arguments) in new (string, string?)[]
        {
            ("find_files", null), ("find_files", "{}"), ("find_files", "[]"), ("find_files", """{"name":"*","limit":0}"""),
            ("find_files", """{"name":"*","under":"C:/x"}"""), ("find_files", """{"name":"*","op":"map"}"""),
            ("find_files", """{"name":"*","depth":1}"""), ("project_map", """{"name":"*"}"""), ("cache_status", """{"x":1}""")
        })
        {
            JsonElement refused = server.Call(tool, arguments, out text);
            Check(refused.GetProperty("isError").GetBoolean() && text.StartsWith("Invalid arguments.", StringComparison.Ordinal)
                && server.Last is null, $"{tool} refuses {arguments}");
        }
        Check(server.ErrorCode("tools/call", "\"name\":\"rm\"," + Meta) == -32602
            && server.ErrorCode("tools/call", Meta) == -32602, "unknown tool");

        server.Next = Response.Failure(1, "root_unreadable");
        Check(server.Call("find_files", """{"name":"*"}""", out text).GetProperty("isError").GetBoolean()
            && text.Contains("root_unreadable"), "a failed search is an error result");
        server.Next = new Response { Code = 3, Reason = "partial", Skipped = 1 };
        Check(!server.Call("find_files", """{"name":"*"}""", out _).GetProperty("isError").GetBoolean(), "a partial search is a result");
    }

    private static void CheckMalformedMessages()
    {
        var server = new Server();
        foreach ((string line, int code, bool hasId) in new[]
        {
            ("{", -32700, false), ("", -32700, false), ("[]", -32600, false), ("1", -32600, false),
            ("""{"jsonrpc":"2.0","id":null,"method":"ping"}""", -32600, false),
            ("""{"jsonrpc":"2.0","id":1.5,"method":"ping"}""", -32600, false),
            ("""{"id":1,"method":"ping"}""", -32600, true), ("""{"jsonrpc":"2.0","id":1}""", -32600, true),
            ("""{"jsonrpc":"2.0","id":1,"method":5}""", -32600, true),
            ("""{"jsonrpc":"2.0","id":1,"method":"\ud800"}""", -32700, false),
            ("""{"jsonrpc":"2.0","id":1,"method":"ping","params":[]}""", -32602, true)
        })
        {
            using JsonDocument reply = JsonDocument.Parse(server.Raw(line)!);
            Check(reply.RootElement.GetProperty("error").GetProperty("code").GetInt32() == code
                && reply.RootElement.TryGetProperty("id", out _) == hasId, $"malformed message {line}");
        }
        Check(server.Raw("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":1}}""") is null
            && server.Raw("""{"jsonrpc":"2.0","id":7,"result":{}}""") is null, "notifications and responses are not answered");
        using JsonDocument text = JsonDocument.Parse(server.Raw("""{"jsonrpc":"2.0","id":"日\"1","method":"ping"}""")!);
        Check(text.RootElement.GetProperty("id").GetString() == "日\"1", "a string id is returned unchanged");
    }

    private static void CheckStream()
    {
        var server = new Server();
        using var input = new MemoryStream(Encoding.UTF8.GetBytes(
            """{"jsonrpc":"2.0","method":"notifications/initialized"}""" + "\r\n"
            + new string(' ', SessionProtocol.MaxInputBytes + 9) + "\n"
            + """{"jsonrpc":"2.0","id":2,"method":"ping"}""" + "\n"));
        using var output = new MemoryStream();
        Check(SessionProtocol.RunAsync(input, output, server.Session, server.Protocol.Handle).GetAwaiter().GetResult() == 0, "EOF");
        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n');
        Check(lines.Length == 3 && lines[0].Contains("-32600") && lines[1] == """{"jsonrpc":"2.0","id":2,"result":{}}""" && lines[2] == "",
            "one line for each answered message");
    }

    private static void Check(bool passed, string description)
    {
        if (!passed)
            throw new InvalidOperationException($"MCP self-test failed ({description}).");
    }

    private sealed class Server : IWorker
    {
        internal Server()
        {
            Session = new AgentSession("off", 16L * 1024 * 1024, TimeSpan.FromSeconds(5), TimeProvider.System, static () => long.MaxValue,
                () => this);
            Protocol = new McpProtocol(Session, @"C:\日本 ""x""");
        }

        internal AgentSession Session { get; }
        internal McpProtocol Protocol { get; }
        internal Request? Last { get; set; }
        internal Response Next { get; set; } = new() { Items = [new ResponseItem("日本/A&B's.cs", 1)], Matched = 1 };
        public int Pid => 1;

        public WorkerReply Execute(Request request, bool retain, long budgetBytes)
        {
            Last = request;
            return new WorkerReply(Next, 0, Retained: false);
        }

        public void Dispose() { }

        internal string? Raw(string line) =>
            Protocol.Handle(new InputLine(Encoding.UTF8.GetBytes(line), TooLong: false)).Json is byte[] json ? Encoding.UTF8.GetString(json) : null;

        internal JsonElement Send(string method, string parameters)
        {
            string reply = Raw("{\"jsonrpc\":\"2.0\",\"id\":9,\"method\":\"" + method + "\",\"params\":{" + parameters + "}}")!;
            Check(!reply.Contains('\n'), "a message is one line");
            using JsonDocument document = JsonDocument.Parse(reply);
            Check(document.RootElement.GetProperty("id").GetInt32() == 9, "reply id");
            return document.RootElement.Clone();
        }

        internal JsonElement Result(string method, string parameters) => Send(method, parameters).GetProperty("result");
        internal int ErrorCode(string method, string parameters) => Send(method, parameters).GetProperty("error").GetProperty("code").GetInt32();

        internal JsonElement Call(string tool, string? arguments, out string text)
        {
            JsonElement result = Result("tools/call",
                $"\"name\":\"{tool}\"," + (arguments is null ? "" : $"\"arguments\":{arguments},") + Meta);
            text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
            return result;
        }
    }
}
