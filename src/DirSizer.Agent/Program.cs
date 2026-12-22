using System.Text;
using System.Text.Json;

namespace DirSizer.Agent;

internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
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
            default:
                Console.Error.WriteLine("The serve command is pending implementation.");
                return WriteResponse(Response.Failure(1, "worker_error"));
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
        return response;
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
