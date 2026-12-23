using System.Text.Json;
using System.Text.Json.Serialization;

namespace DirSizer.Agent;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record WorkerCommand(
    [property: JsonRequired] Request Request,
    [property: JsonRequired] bool Retain,
    [property: JsonRequired] long BudgetBytes);

internal static class WorkerProtocol
{
    internal static async Task RunAsync(Stream input, Stream output,
        Func<Request, bool, long, CancellationToken, WorkerReply> execute)
    {
        using var reader = new StreamReader(input, SessionProtocol.Utf8, detectEncodingFromByteOrderMarks: false,
            leaveOpen: true);
        var disconnected = new CancellationTokenSource();
        Task<string?> pending = ReadFromParent(reader, disconnected);
        try
        {
            while (await pending.ConfigureAwait(false) is string line)
            {
                WorkerCommand? command = JsonSerializer.Deserialize(line, SessionJsonContext.Default.WorkerCommand);
                if (command?.Request?.Op is not ("find" or "map") || command.BudgetBytes < 0)
                    throw new JsonException("Invalid worker command.");

                // The parent sends one command at a time. The pending read sees pipe closure during the scan.
                pending = ReadFromParent(reader, disconnected);
                CancellationToken stop = disconnected.Token;
                stop.ThrowIfCancellationRequested();
                WorkerReply reply = execute(command.Request, command.Retain, command.BudgetBytes, stop);
                stop.ThrowIfCancellationRequested();
                byte[] json = JsonSerializer.SerializeToUtf8Bytes(reply, AgentJsonContext.Default.WorkerReply);
                await SessionProtocol.WriteLineAsync(output, json, stop).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (disconnected.IsCancellationRequested)
        {
            // The parent closed its pipe while processing a command.
        }
        finally
        {
            // Dispose only after the outstanding reader has finished using the disconnect signal.
            _ = pending.ContinueWith(static (task, state) =>
            {
                _ = task.Exception;
                ((CancellationTokenSource)state!).Dispose();
            }, disconnected, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private static async Task<string?> ReadFromParent(StreamReader reader, CancellationTokenSource disconnected)
    {
        try
        {
            if (await reader.ReadLineAsync().ConfigureAwait(false) is string line)
                return line;
        }
        catch (IOException)
        {
            // A broken pipe is equivalent to EOF.
        }

        await disconnected.CancelAsync().ConfigureAwait(false);
        return null;
    }
}
