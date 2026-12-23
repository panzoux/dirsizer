using System.Text;
using System.Text.Json;

namespace DirSizer.Agent;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        if (args.Length > 0 && args[0] == ProcessWorker.CommandArgument)
            return await RunWorkerAsync(args).ConfigureAwait(false);

        CliCommand? command = CommandLine.Parse(args);
        if (command is null)
        {
            Console.Error.WriteLine("Invalid arguments. Run dirsizer-agent --help for usage.");
            // Only protocol messages may appear on the standard output of an MCP server.
            if (args.Length > 0 && args[0] == "mcp")
                return 2;
            if (args.Length > 0 && args[0] == "usage")
                return WriteResponse(UsageResponse.FromResult(UsageResult.Failure(UsageSort.Allocated, 2, "invalid_request")));
            return WriteResponse(Response.Failure(2, "invalid_request"));
        }

        switch (command.Kind)
        {
            case CommandKind.Help:
                Console.WriteLine(CommandLine.Help);
                return 0;
            case CommandKind.SelfTest:
                try
                {
                    ContractSelfTests.Run();
                    ScanSelfTests.Run();
                    IgnoreSelfTests.Run();
                    QuerySelfTests.Run();
                    CacheSelfTests.Run();
                    IndexedTreeSelfTests.Run();
                    SessionSelfTests.Run();
                    McpSelfTests.Run();
                    UsageProbeSelfTests.Run();
                    UsageAggregateSelfTests.Run();
                    UsageContractSelfTests.Run();
                    Console.WriteLine("dirsizer-agent self-test passed.");
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"dirsizer-agent self-test failed. {ex.Message}");
                    return 1;
                }
            case CommandKind.Find:
            case CommandKind.Map:
                return WriteResponse(RunQuery(command.Request!, command.Root, command.Gitignore));
            case CommandKind.Usage:
                return WriteResponse(UsageResponse.FromResult(RunUsage(command.Root, command.Usage!)));
            case CommandKind.Serve:
            case CommandKind.Mcp:
                return await RunServeAsync(command).ConfigureAwait(false);
            default:
                Console.Error.WriteLine("Invalid command.");
                return WriteResponse(Response.Failure(1, "worker_error"));
        }
    }

    private static async Task<int> RunServeAsync(CliCommand command)
    {
        bool mcp = command.Kind == CommandKind.Mcp;
        int Fail(Response failure) => mcp ? failure.Code : WriteResponse(failure);
        RootPath root;
        string? error;
        try
        {
            error = RootValidation.Validate(command.Root, out root);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Root validation failed. {ex.Message}");
            return Fail(Response.Failure(1, "worker_error"));
        }
        if (error is not null)
        {
            Response failure = Response.Failure(error == "invalid_request" ? 2 : 1, error);
            WriteQueryDiagnostic(failure.Reason, failure.Skipped);
            return Fail(failure);
        }

        string? executable = Environment.ProcessPath;
        if (executable is null || string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Serve mode requires the agent executable or application host.");
            return Fail(Response.Failure(1, "worker_error"));
        }

        try
        {
            using Stream input = Console.OpenStandardInput();
            using Stream output = Console.OpenStandardOutput();
            var session = new AgentSession(command.Cache, command.BudgetMiB * 1024L * 1024,
                TimeSpan.FromSeconds(command.IdleSeconds), TimeProvider.System, AvailableMemory.ReadBytes,
                () => ProcessWorker.Start(executable, root.Display, command.Gitignore));
            Task<int> run = mcp
                ? SessionProtocol.RunAsync(input, output, session, new McpProtocol(session, root.Display).Handle)
                : SessionProtocol.RunAsync(input, output, session);
            return await run.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Serve failed. {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunWorkerAsync(string[] args)
    {
        if (args.Length != 3 || string.IsNullOrWhiteSpace(args[1]) || args[2] is not ("on" or "off") || !Console.IsInputRedirected || !Console.IsOutputRedirected)
        {
            Console.Error.WriteLine("The internal worker requires a root, a gitignore setting, and redirected standard input and output.");
            return 2;
        }

        try
        {
            using Stream input = Console.OpenStandardInput();
            using Stream output = Console.OpenStandardOutput();
            var engine = new WorkerEngine(new DiskSource(args[1], gitignore: args[2] == "on"));
            await WorkerProtocol.RunAsync(input, output, engine.Execute).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Worker failed. {ex.Message}");
            return 1;
        }
    }

    private static Response RunQuery(Request request, string root, bool gitignore)
    {
        Response response;
        try
        {
            var source = new DiskSource(root, gitignore);
            IQuery query = QueryFactory.Create(request);
            ScanReport scan = source.Visit(query.Accept, CancellationToken.None, request.Under);
            response = query.Finish(scan);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Query failed. {ex.Message}");
            return Response.Failure(1, "worker_error");
        }

        WriteQueryDiagnostic(response.Reason, response.Skipped);
        if (response.Notice == "under_not_found")
            Console.Error.WriteLine("The --under directory was not found in the scanned tree.");
        else if (response.Notice == "under_excluded")
            Console.Error.WriteLine("The --under directory is excluded by name or by .gitignore. Pass it as --root to search it, with --gitignore off if its files are ignored too.");
        return response;
    }

    private static UsageResult RunUsage(string root, UsageOptions options)
    {
        UsageResult result;
        try
        {
            result = UsageAggregator.Scan(root, options.Sort, options.Limit);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Usage scan failed. {ex.Message}");
            return UsageResult.Failure(options.Sort, 1, "worker_error");
        }

        switch (result.Reason)
        {
            case "unsupported_volume":
                Console.Error.WriteLine("Usage requires a local NTFS volume.");
                break;
            case "overflow":
                Console.Error.WriteLine("The usage totals exceed the supported 64-bit range.");
                break;
            case "partial":
                Console.Error.WriteLine("Some paths could not be fully counted in the usage scan.");
                break;
            default:
                WriteQueryDiagnostic(result.Reason, result.Skipped);
                break;
        }
        return result;
    }

    private static void WriteQueryDiagnostic(string? reason, int skipped)
    {
        switch (reason)
        {
            case "invalid_request":
                Console.Error.WriteLine("The root must be a local directory below a drive root with no reparse points in its path.");
                break;
            case "root_unreadable":
                Console.Error.WriteLine("The root directory could not be read.");
                break;
            case "partial":
                Console.Error.WriteLine($"The scan skipped {skipped} directories.");
                break;
            case "worker_error":
                Console.Error.WriteLine("The query could not be completed.");
                break;
        }
    }

    private static int WriteResponse(Response response)
    {
        Response bounded = ResponseLimit.Apply(response);
        return WriteJsonLine(JsonSerializer.Serialize(bounded, AgentJsonContext.Default.Response), bounded.Code);
    }

    private static int WriteResponse(UsageResponse response)
    {
        UsageResponse bounded = ResponseLimit.Apply(response);
        return WriteJsonLine(JsonSerializer.Serialize(bounded, AgentJsonContext.Default.UsageResponse), bounded.Code);
    }

    private static int WriteJsonLine(string json, int code)
    {
        Console.Write(json);
        Console.Write('\n');
        Console.Out.Flush();
        return code;
    }
}
