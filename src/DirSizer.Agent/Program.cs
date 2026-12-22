using System.Text;
using System.Text.Json;

namespace DirSizer.Agent;

internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        CliCommand? command = CommandLine.Parse(args);
        switch (command?.Kind)
        {
            case null:
                Console.Error.WriteLine("Invalid arguments. Run dirsizer-agent --help for usage.");
                return WriteResponse(Response.Failure(2, "invalid_request"));
            case CommandKind.Help:
                Console.WriteLine(CommandLine.Help);
                return 0;
            case CommandKind.SelfTest:
                try
                {
                    ContractSelfTests.Run();
                    Console.WriteLine("dirsizer-agent self-test passed.");
                    return 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"dirsizer-agent self-test failed. {ex.Message}");
                    return 1;
                }
            default:
                Console.Error.WriteLine("This dirsizer-agent operation is pending implementation.");
                return WriteResponse(Response.Failure(1, "worker_error"));
        }
    }

    private static int WriteResponse(Response response)
    {
        Console.Write(JsonSerializer.Serialize(response, AgentJsonContext.Default.Response));
        Console.Write('\n');
        Console.Out.Flush();
        return response.Code;
    }
}
