using System.Text.Json;

namespace DirSizer.Agent;

internal static class ContractSelfTests
{
    internal static void Run()
    {
        CheckCommandLine();
        CheckRequests();
        CheckResponses();
    }

    private static void CheckCommandLine()
    {
        Check(CommandLine.Parse(["--help"])?.Kind == CommandKind.Help, "help");
        Check(CommandLine.Parse(["--self-test"])?.Kind == CommandKind.SelfTest, "self-test");
        Check(CommandLine.Parse(["find", "*.cs"]) == new CliCommand(CommandKind.Find,
            new Request("find", "*.cs")), "find defaults");
        Check(CommandLine.Parse(["find", "*.cs", "--path-filter", "src/**/*.cs", "--under", @"src\sub",
            "--limit", "200", "--root", @"C:\repo name"]) == new CliCommand(CommandKind.Find,
            new Request("find", "*.cs", "src/**/*.cs", "src/sub", 200), @"C:\repo name"), "find options");
        Check(CommandLine.Parse(["map", "--depth", "8", "--limit", "1"]) == new CliCommand(CommandKind.Map,
            new Request("map", Depth: 8, Limit: 1)), "map options");
        Check(CommandLine.Parse(["find", "--literal.cs", "--under", "--src", "--root", "--repo"])
            == new CliCommand(CommandKind.Find, new Request("find", "--literal.cs", Under: "--src"), "--repo"),
            "option-like literals");
        foreach (string[] args in new string[][] { ["find", "*"], ["map"], ["serve", "--root", "."] })
        {
            Check(CommandLine.Parse(args)!.Gitignore && CommandLine.Parse([.. args, "--gitignore", "on"])!.Gitignore
                && !CommandLine.Parse([.. args, "--gitignore", "off"])!.Gitignore, $"{args[0]} gitignore option");
            Check(CommandLine.Parse([.. args, "--gitignore", "no"]) is null, $"{args[0]} rejects other gitignore values");
        }
        Check(CommandLine.Parse(["usage", "--gitignore", "off"]) is null, "usage always counts ignored files");
        Check(CommandLine.Parse(["serve", "--root", "."]) == new CliCommand(CommandKind.Serve), "serve defaults");
        Check(CommandLine.Parse(["serve", "--idle-sec", "5", "--cache", "idle", "--root", ".",
            "--budget-mib", "16"]) == new CliCommand(CommandKind.Serve, Cache: "idle", BudgetMiB: 16,
            IdleSeconds: 5), "serve options in any order");

        string[][] invalid =
        [
            [], ["--help", "map"], ["status"], ["find"], ["find", ""], ["find", "src/*.cs"],
            ["find", "*", "--path-filter", "src//*.cs"], ["find", "*", "--path-filter", ""],
            ["map", "--unknown", "1"], ["map", "--root", ""], ["map", "--root"], ["map", "--root", "--under", "src"],
            ["map", "--limit=1"], ["map", "--limit", "2", "--limit", "3"], ["map", "--limit", "201"],
            ["map", "--limit", "0"], ["map", "--depth", "9"], ["map", "--depth", "0"], ["map", "--depth", "1.0"],
            ["map", "--under", "../outside"], ["map", "--under", @"C:\src"], ["map", "--under", "/src"],
            ["map", "--under", "src//sub"], ["map", "--under", "src/."], ["map", "--under", "src."],
            ["map", "--under", "src /sub"], ["map", "--under", "src:sub"], ["map", "--under", "src/"],
            ["map", "--path-filter", "*"], ["find", "*", "--depth", "1"], ["find", "*", "--fresh", "true"],
            ["serve"], ["serve", "--root", ".", "--cache", "OFF"], ["serve", "--root", ".", "--limit", "1"],
            ["serve", "--root", ".", "--budget-mib", "16"], ["serve", "--root", ".", "--idle-sec", "60", "--cache", "keep"],
            ["serve", "--root", ".", "--cache", "keep", "--budget-mib", "513"],
            ["serve", "--root", ".", "--cache", "idle", "--idle-sec", "4"]
        ];
        foreach (string[] args in invalid)
            Check(CommandLine.Parse(args) is null, $"invalid arguments accepted ({string.Join(' ', args)})");
    }

    private static void CheckRequests()
    {
        Request find = ReadRequest("""{"op":"find","name":"*.cs","pathFilter":"src/**/*.cs","under":"src\\sub","limit":200,"fresh":true}""");
        Check(find == new Request("find", "*.cs", "src/**/*.cs", "src/sub", 200, Fresh: true), "find JSON values");
        Request map = ReadRequest("""{"depth":8,"op":"map"}""");
        Check(map == new Request("map", Depth: 8), "map JSON defaults and field order");
        Check(ReadRequest("""{"op":"find","name":"*"}""") == new Request("find", "*"), "find JSON defaults");

        foreach (Request request in new[] { find, map, new Request("status"), new Request("release") })
        {
            string serialized = JsonSerializer.Serialize(request, AgentJsonContext.Default.Request);
            Check(ReadRequest(serialized) == request, $"{request.Op} JSON round trip");
        }

        string[] invalid =
        [
            "{", "null", "[]", "{}", "1", """{"op":"Find","name":"*"}""", """{"Op":"map"}""",
            """{"op":null}""", """{"op":"find"}""", """{"op":"find","name":null}""",
            """{"op":"find","Name":"*"}""", """{"op":"find","name":1}""", """{"op":"find","name":"a/b"}""",
            """{"op":"find","name":"*","name":"*"}""", """{"op":"map","\u006fp":"map"}""",
            """{"op":"map","\uD800":0}""", """{"op":"find","name":"\uD800"}""",
            """{"op":"find","name":"*","pathFilter":"../*"}""", """{"op":"find","name":"*","pathFilter":null}""",
            """{"op":"find","name":"*","depth":2}""", """{"op":"map","root":"elsewhere"}""",
            """{"op":"map","name":"*"}""", """{"op":"map","under":"../outside"}""",
            """{"op":"map","depth":0}""", """{"op":"map","limit":1.5}""", """{"op":"map","limit":2147483648}""",
            """{"op":"map","limit":"10"}""", """{"op":"map","fresh":"true"}""",
            """{"op":"status","fresh":false}""", """{"op":"release","under":"."}"""
        ];
        foreach (string json in invalid)
        {
            try
            {
                _ = ReadRequest(json);
            }
            catch (JsonException)
            {
                continue;
            }
            throw new InvalidOperationException($"Invalid request JSON accepted ({json}).");
        }
    }

    private static void CheckResponses()
    {
        var response = new Response
        {
            Items = [new ResponseItem("src/日本.cs", 0), new ResponseItem("src", 0, 1)],
            Matched = 2,
            Truncated = true
        };
        string json = JsonSerializer.Serialize(response, AgentJsonContext.Default.Response);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        Check(root.GetProperty("v").GetInt32() == 1 && root.GetProperty("code").GetInt32() == 0
            && root.GetProperty("matched").GetInt64() == 2 && root.GetProperty("truncated").GetBoolean()
            && root.GetProperty("skipped").GetInt32() == 0 && root.GetProperty("source").GetString() == "scan"
            && root.GetProperty("generation").GetInt64() == 0 && root.GetProperty("ageMs").GetInt64() == 0
            && root.GetProperty("reason").ValueKind == JsonValueKind.Null && root.GetProperty("excluded").GetInt64() == 0
            && root.GetProperty("notice").ValueKind == JsonValueKind.Null && root.GetProperty("upToDate").GetBoolean(), "response fields");
        JsonElement items = root.GetProperty("items");
        Check(items[0].GetProperty("path").GetString() == "src/日本.cs" && items[0].GetProperty("bytes").GetInt64() == 0
            && !items[0].TryGetProperty("files", out _) && items[1].GetProperty("files").GetInt64() == 1, "response item fields");

        var worker = new WorkerReply(response, 512, true);
        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(worker, AgentJsonContext.Default.WorkerReply);
        WorkerReply decoded = JsonSerializer.Deserialize(payload, AgentJsonContext.Default.WorkerReply);
        Check(decoded.Result.Items.AsSpan().SequenceEqual(response.Items) && decoded.Result.Matched == 2
            && decoded.IndexBytes == 512 && decoded.Retained, "worker reply round trip");

        Response invalid = Response.Failure(2, "invalid_request");
        Check(invalid.Code == 2 && invalid.Reason == "invalid_request" && invalid.Source == "none"
            && invalid.Items.Length == 0 && invalid.Matched == 0 && !invalid.Truncated && invalid.Skipped == 0
            && invalid.Generation == 0 && invalid.AgeMs == 0 && !invalid.UpToDate, "invalid request envelope");
    }

    private static Request ReadRequest(string json) =>
        JsonSerializer.Deserialize(json, AgentJsonContext.Default.Request)
        ?? throw new JsonException("Missing request.");

    private static void Check(bool passed, string check)
    {
        if (!passed)
            throw new InvalidOperationException($"Check failed ({check}).");
    }
}
