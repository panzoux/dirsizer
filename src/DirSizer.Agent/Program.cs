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
                    QuerySelfTests.Run();
                    CacheSelfTests.Run();
                    SessionSelfTests.Run();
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
                return WriteResponse(RunQuery(command.Request!, command.Root));
            case CommandKind.Serve:
                return await RunServeAsync(command).ConfigureAwait(false);
            default:
                Console.Error.WriteLine("Invalid command.");
                return WriteResponse(Response.Failure(1, "worker_error"));
        }
    }

    private static async Task<int> RunServeAsync(CliCommand command)
    {
        RootPath root;
        string? error;
        try
        {
            error = RootValidation.Validate(command.Root, out root);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Root validation failed. {ex.Message}");
            return WriteResponse(Response.Failure(1, "worker_error"));
        }
        if (error is not null)
        {
            Response failure = Response.Failure(error == "invalid_request" ? 2 : 1, error);
            WriteQueryDiagnostic(failure);
            return WriteResponse(failure);
        }

        string? executable = Environment.ProcessPath;
        if (executable is null || string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            Console.Error.WriteLine("Serve mode requires the agent executable or application host.");
            return WriteResponse(Response.Failure(1, "worker_error"));
        }

        try
        {
            using Stream input = Console.OpenStandardInput();
            using Stream output = Console.OpenStandardOutput();
            var session = new AgentSession(command.Cache, command.BudgetMiB * 1024L * 1024,
                TimeSpan.FromSeconds(command.IdleSeconds), TimeProvider.System, AvailableMemory.ReadBytes,
                () => ProcessWorker.Start(executable, root.Display));
            return await SessionProtocol.RunAsync(input, output, session).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Serve failed. {ex.Message}");
            return 1;
        }
    }

    private static async Task<int> RunWorkerAsync(string[] args)
    {
        if (args.Length != 2 || string.IsNullOrWhiteSpace(args[1]) || !Console.IsInputRedirected || !Console.IsOutputRedirected)
        {
            Console.Error.WriteLine("The internal worker requires a root and redirected standard input and output.");
            return 2;
        }

        try
        {
            using Stream input = Console.OpenStandardInput();
            using Stream output = Console.OpenStandardOutput();
            var engine = new WorkerEngine(new DiskSource(args[1]));
            await WorkerProtocol.RunAsync(input, output, engine.Execute).ConfigureAwait(false);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Worker failed. {ex.Message}");
            return 1;
        }
    }

    private static Response RunQuery(Request request, string root)
    {
        Response response;
        try
        {
            var source = new DiskSource(root);
            IQuery query = QueryFactory.Create(request);
            ScanReport scan = source.Visit(query.Accept, CancellationToken.None);
            response = query.Finish(scan);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Query failed. {ex.Message}");
            return Response.Failure(1, "worker_error");
        }

        WriteQueryDiagnostic(response);
        return response;
    }

    private static void WriteQueryDiagnostic(Response response)
    {
        switch (response.Reason)
        {
            case "invalid_request":
                Console.Error.WriteLine("The root must be a local directory below a drive root with no reparse points in its path.");
                break;
            case "root_unreadable":
                Console.Error.WriteLine("The root directory could not be read.");
                break;
            case "partial":
                Console.Error.WriteLine($"The scan skipped {response.Skipped} directories.");
                break;
            case "worker_error":
                Console.Error.WriteLine("The query could not be completed.");
                break;
        }
    }

    private static int WriteResponse(Response response)
    {
        Response bounded = ResponseLimit.Apply(response);
        Console.Write(JsonSerializer.Serialize(bounded, AgentJsonContext.Default.Response));
        Console.Write('\n');
        Console.Out.Flush();
        return bounded.Code;
    }
}
