using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace DirSizer.Agent;

internal sealed record SessionStatusResponse : Response
{
    public string Cache { get; init; } = "off";
    public int? WorkerPid { get; init; }
    public long IndexBytes { get; init; }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(SessionStatusResponse))]
[JsonSerializable(typeof(WorkerCommand))]
internal sealed partial class SessionJsonContext : JsonSerializerContext
{
}

internal readonly record struct InputLine(ReadOnlyMemory<byte> Bytes, bool TooLong);

// Json is null when the line must not be answered. Searched starts the idle timer once the reply is written.
internal readonly record struct LineReply(byte[]? Json, bool Searched = false);

internal static class SessionProtocol
{
    internal const int MaxInputBytes = 64 * 1024;
    internal static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] Newline = [(byte)'\n'];

    internal static Task<int> RunAsync(Stream input, Stream output, AgentSession session,
        CancellationToken stop = default) => RunAsync(input, output, session, line => Handle(session, line), stop);

    // Answers one line at a time, and releases the index on time while waiting for the next.
    internal static async Task<int> RunAsync(Stream input, Stream output, AgentSession session,
        Func<InputLine, LineReply> handle, CancellationToken stop = default)
    {
        using (session)
        {
            var lines = new RequestLines(input);
            while (true)
            {
                stop.ThrowIfCancellationRequested();
                Task<InputLine?> pending = lines.ReadAsync(stop);
                while (!pending.IsCompleted)
                {
                    TimeSpan delay = session.TimeUntilCheck();
                    if (delay == Timeout.InfiniteTimeSpan)
                        break;

                    using var timerStop = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    Task timer = Task.Delay(delay, session.Clock, timerStop.Token);
                    await Task.WhenAny(pending, timer).ConfigureAwait(false);
                    timerStop.Cancel();
                    stop.ThrowIfCancellationRequested();
                    session.CheckWaiting();
                }

                InputLine? line = await pending.WaitAsync(stop).ConfigureAwait(false);
                if (line is null)
                    return 0;

                // Process any deadline reached while waiting before accepting another operation.
                session.CheckWaiting();
                LineReply reply = handle(line.Value);
                if (reply.Json is not null)
                    await WriteLineAsync(output, reply.Json, stop).ConfigureAwait(false);
                if (reply.Searched)
                    session.SearchResponseWritten();
            }
        }
    }

    internal static async Task WriteLineAsync(Stream output, ReadOnlyMemory<byte> json, CancellationToken stop)
    {
        await output.WriteAsync(json, stop).ConfigureAwait(false);
        await output.WriteAsync(Newline.AsMemory(), stop).ConfigureAwait(false);
        await output.FlushAsync(stop).ConfigureAwait(false);
    }

    private static LineReply Handle(AgentSession session, InputLine line)
    {
        Request? request = ReadRequest(line);
        Response response = request is null
            ? Response.Failure(2, "invalid_request")
            : session.Execute(request);
        byte[] json = response is SessionStatusResponse status
            ? JsonSerializer.SerializeToUtf8Bytes(status, SessionJsonContext.Default.SessionStatusResponse)
            : JsonSerializer.SerializeToUtf8Bytes(ResponseLimit.Apply(response), AgentJsonContext.Default.Response);
        return new LineReply(json, Searched: request?.Op is "find" or "map");
    }

    private static Request? ReadRequest(InputLine line)
    {
        if (line.TooLong)
            return null;
        try
        {
            _ = Utf8.GetCharCount(line.Bytes.Span);
            return JsonSerializer.Deserialize(line.Bytes.Span, AgentJsonContext.Default.Request);
        }
        catch (Exception ex) when (ex is JsonException or DecoderFallbackException)
        {
            return null;
        }
    }

    private sealed class RequestLines(Stream input)
    {
        private readonly byte[] buffer = new byte[4096];
        // One extra byte accommodates CRLF without counting CR as part of the JSON.
        private readonly byte[] line = new byte[MaxInputBytes + 1];
        private int next;
        private int end;

        internal async Task<InputLine?> ReadAsync(CancellationToken stop)
        {
            int used = 0;
            bool discarding = false;
            while (true)
            {
                if (next == end)
                {
                    next = 0;
                    end = await input.ReadAsync(buffer.AsMemory(), stop).ConfigureAwait(false);
                    if (end == 0)
                        return used == 0 && !discarding ? null : Finish(used, discarding);
                }

                int lf = buffer.AsSpan(next, end - next).IndexOf((byte)'\n');
                int length = lf < 0 ? end - next : lf;
                if (!discarding && length <= line.Length - used)
                {
                    buffer.AsSpan(next, length).CopyTo(line.AsSpan(used));
                    used += length;
                }
                else
                {
                    discarding = true;
                }

                next += length;
                if (lf >= 0)
                {
                    next++;
                    return Finish(used, discarding);
                }
            }
        }

        private InputLine Finish(int length, bool discarding)
        {
            if (length > 0 && line[length - 1] == (byte)'\r')
                length--;
            return new InputLine(line.AsMemory(0, length), discarding || length > MaxInputBytes);
        }
    }
}
