using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace DirSizer.Agent;

internal sealed class ProcessWorker : IWorker, IWorkerExitStatus
{
    internal const string CommandArgument = "--internal-worker";
    private const int GracefulExitMilliseconds = 2000;

    private readonly Process process;
    private bool disposed;

    private ProcessWorker(Process process) => this.process = process;

    public int Pid => process.Id;
    public bool HasExited => process.HasExited;

    internal static ProcessWorker Start(string executable, string root, bool gitignore)
    {
        if (!Path.IsPathFullyQualified(executable)
            || string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Serve mode requires the agent executable or application host.");

        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            StandardInputEncoding = SessionProtocol.Utf8,
            StandardOutputEncoding = SessionProtocol.Utf8
        };
        info.ArgumentList.Add(CommandArgument);
        info.ArgumentList.Add(root);
        info.ArgumentList.Add(gitignore ? "on" : "off");
        Process process = Process.Start(info) ?? throw new InvalidOperationException("Could not start the agent worker.");
        return new ProcessWorker(process);
    }

    public WorkerReply Execute(Request request, bool retain, long budgetBytes)
    {
        if (process.HasExited)
            throw new IOException("The agent worker has exited.");

        StreamWriter input = process.StandardInput;
        input.Write(JsonSerializer.Serialize(new WorkerCommand(request, retain, budgetBytes),
            SessionJsonContext.Default.WorkerCommand));
        input.Write('\n');
        input.Flush();

        string? line = process.StandardOutput.ReadLine();
        if (line is null || process.HasExited)
            throw new IOException("The agent worker exited without a complete reply.");
        return JsonSerializer.Deserialize(line, AgentJsonContext.Default.WorkerReply);
    }

    public void Dispose()
    {
        if (disposed)
            return;
        disposed = true;

        try
        {
            try
            {
                // Closing stdin signals both the worker's request loop and an active scan.
                process.StandardInput.Dispose();
            }
            catch (IOException)
            {
                // A worker that closed its pipe may still need to be reaped.
            }

            if (!process.WaitForExit(GracefulExitMilliseconds))
            {
                try
                {
                    process.Kill();
                }
                catch (Exception ex) when (ex is (InvalidOperationException or Win32Exception) && process.HasExited)
                {
                    // It exited between the wait and the kill.
                }
                process.WaitForExit();
            }
        }
        finally
        {
            try
            {
                process.StandardOutput.Dispose();
            }
            finally
            {
                process.Dispose();
            }
        }
    }
}
