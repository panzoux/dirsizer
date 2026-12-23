using System.Text;
using System.Text.Json;

namespace DirSizer.Agent;

internal static class SessionSelfTests
{
    private const long MiB = 1024 * 1024;
    private static readonly Request Map = new("map");
    private static readonly Request Status = new("status");
    private static readonly Request Release = new("release");

    internal static void Run()
    {
        CheckRetention();
        CheckIdle();
        CheckPressure();
        CheckBudgetAndFailures();
        CheckExternalLines();
        CheckWorkerPipe();
    }

    private static void CheckRetention()
    {
        using var off = new Harness("off");
        for (int i = 0; i < 2; i++)
        {
            Response result = off.Session.Execute(Map);
            Check(result is { Code: 0, Source: "scan", Generation: 0, AgeMs: 0, Reason: null }
                && off.Last is { Disposed: true, AttemptsToRetain: 0 }, "off stops worker before response");
            Check(off.Session.Execute(Status) is SessionStatusResponse { WorkerPid: null, IndexBytes: 0 },
                "off status is empty");
        }
        Check(off.Workers.Count == 2 && off.MemoryReads == 0, "off starts a new worker with no retention policy");

        using var keep = new Harness("keep");
        Response built = keep.Session.Execute(Map);
        Check(built is { Source: "build", Generation: 1, AgeMs: 0 }, "first generation");
        keep.Clock.Advance(TimeSpan.FromMilliseconds(123));
        Check(keep.Session.Execute(Map) is { Source: "hit", Generation: 1, AgeMs: 123 }
            && keep.Workers.Count == 1, "hit uses the original worker and monotonic build time");
        keep.Reply = new WorkerReply(new Response { Source = "update" }, 50, true);
        Check(keep.Session.Execute(Map) is { Source: "update", Generation: 2, AgeMs: 0 } && keep.Workers.Count == 1,
            "an update is a new generation from the same worker");
        keep.Reply = new WorkerReply(new Response { Source = "build" }, 42, true);
        Check(keep.Session.Execute(Map) is { Source: "build", Generation: 3 } && keep.Workers.Count == 1,
            "a worker may rebuild when its changes cannot be followed");
        keep.Reply = null;
        keep.Clock.Advance(TimeSpan.FromMilliseconds(123));
        Check(keep.Session.Execute(Status) is SessionStatusResponse
            { Cache: "keep", WorkerPid: 1, IndexBytes: 42, Generation: 3, AgeMs: 123, UpToDate: false, Source: "none" },
            "status reports ready state");
        Check(keep.Session.Execute(Map with { Fresh = true }) is { Source: "build", Generation: 4 }
            && keep.Workers[0].Disposed, "fresh stops the original worker before rebuilding");

        for (int i = 0; i < 2; i++)
            Check(keep.Session.Execute(Release) is SessionStatusResponse
                { Code: 0, WorkerPid: null, IndexBytes: 0, Generation: 0, AgeMs: 0, Reason: null }
                && keep.Last.Disposed, "release is idempotent and waits for exit");
        Check(keep.Session.Execute(Map) is { Source: "build", Generation: 5 }, "release preserves generation counter");
        keep.Session.Dispose();
        Check(keep.Last.Disposed, "session disposal releases a retained worker");
    }

    private static void CheckIdle()
    {
        using var h = new Harness("idle");
        Check(h.Session.Execute(Map).Source == "build", "idle session builds");
        h.Clock.Advance(TimeSpan.FromSeconds(8));
        h.Session.SearchResponseWritten();
        h.Clock.Advance(TimeSpan.FromSeconds(4));
        h.Session.CheckWaiting();
        Check(h.Session.Execute(Status) is SessionStatusResponse { WorkerPid: 1 }
            && h.Session.TimeUntilCheck() == TimeSpan.FromSeconds(1), "idle starts after flush");

        h.DuringExecute = () =>
        {
            h.Clock.Advance(TimeSpan.FromSeconds(10));
            Check(!h.Last.Disposed, "no idle expiry during a search");
        };
        Check(h.Session.Execute(Map) is { Source: "hit", Generation: 1 }, "search accepted before expiry completes");
        h.DuringExecute = null;
        h.Clock.Advance(TimeSpan.FromSeconds(7));
        h.Session.SearchResponseWritten();
        h.Clock.Advance(TimeSpan.FromSeconds(4));
        h.Session.CheckWaiting();
        Check(h.Session.Execute(Status) is SessionStatusResponse { WorkerPid: 1 }, "status shortly before expiry");
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.Session.CheckWaiting();
        Check(h.Session.Execute(Status) is SessionStatusResponse { WorkerPid: null, Generation: 0 }
            && h.Last.Disposed, "status does not reset the five-second idle deadline");
        Check(h.Session.Execute(Map) is { Source: "build", Generation: 2 }, "idle timeout permits a new generation");
    }

    private static void CheckPressure()
    {
        using var h = new Harness("keep");
        h.Available = 511 * MiB;
        Check(h.Session.Execute(Map) is { Source: "scan", Reason: "pressure", Generation: 0 }
            && h.Last is { AttemptsToRetain: 0, Disposed: true }, "511 MiB disables retention");
        h.Available = null;
        Check(h.Session.Execute(Map) is { Source: "scan", Reason: "pressure", Generation: 0 },
            "failed memory probe disables retention");
        h.Available = 512 * MiB;
        Check(h.Session.Execute(Map) is { Source: "build", Reason: null, Generation: 1 },
            "512 MiB permits retention");

        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.DuringExecute = () => h.Available = 511 * MiB;
        Check(h.Session.Execute(Map) is { Source: "hit", Generation: 1, AgeMs: 1000, Reason: "pressure" }
            && h.Last.Disposed, "pressure after search preserves that answer's generation");
        h.DuringExecute = null;
        Check(h.Session.Execute(Status) is SessionStatusResponse { WorkerPid: null, Generation: 0, Reason: "pressure" },
            "status reports pressure release");
        h.Available = 512 * MiB;
        Check(h.Session.Execute(Map) is { Source: "build", Reason: null, Generation: 2 },
            "recovery permits rebuilding");

        int samples = h.MemoryReads;
        h.Available = 511 * MiB;
        h.Clock.Advance(TimeSpan.FromSeconds(4));
        h.Session.CheckWaiting();
        Check(h.MemoryReads == samples && !h.Last.Disposed, "pressure poll waits five seconds");
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        h.Session.CheckWaiting();
        Check(h.MemoryReads == samples + 1 && h.Last.Disposed, "waiting pressure poll releases immediately");
        h.Reply = new WorkerReply(new Response { Code = 3, Skipped = 1, Reason = "partial" }, 0, false);
        Check(h.Session.Execute(Map) is { Code: 3, Reason: "partial", Source: "scan", Generation: 0 },
            "partial outranks pressure");
    }

    private static void CheckBudgetAndFailures()
    {
        using var h = new Harness("keep");
        h.Reply = new WorkerReply(new Response
        {
            Items = [new ResponseItem("dir", 2, 1)],
            Matched = 1,
            Reason = "budget"
        }, 0, false);
        Check(h.Session.Execute(Map) is { Source: "scan", Reason: "budget", Items.Length: 1 }
            && h.Last.Disposed, "budget fallback preserves scan results and stops worker");
        h.Reply = null;
        Check(h.Session.Execute(Map) is { Source: "scan", Reason: "budget" } && h.Last.AttemptsToRetain == 0,
            "budget suppresses subsequent builds");
        Check(h.Session.Execute(Status) is SessionStatusResponse { WorkerPid: null, Reason: "budget" },
            "status reports budget suppression");
        SubsystemFailure(h);
        Check(h.Session.Execute(Map with { Fresh = true }) is { Source: "build", Generation: 1 },
            "fresh clears budget suppression");
        h.Last.HasExited = true;
        h.Session.CheckWaiting();
        Check(h.Session.Execute(Status) is SessionStatusResponse { WorkerPid: null, Generation: 0 }
            && h.Last.Disposed, "unobserved worker exit clears state");
        Check(h.Session.Execute(Map) is { Code: 1, Reason: "worker_error", Source: "none" }
            && h.Workers.Count == 4, "worker exit reports one failure");
        Check(h.Session.Execute(Map) is { Source: "build", Generation: 2 }, "worker exit recovery");
        h.Reply = new WorkerReply(new Response { Reason = "budget" }, 0, false);
        _ = h.Session.Execute(Map with { Fresh = true });
        _ = h.Session.Execute(Release);
        h.Reply = null;
        Check(h.Session.Execute(Map) is { Source: "build", Generation: 3 }, "release also clears budget suppression");
    }

    private static void SubsystemFailure(Harness h)
    {
        h.DuringExecute = static () => throw new IOException("Fake child pipe closed.");
        Check(h.Session.Execute(Map) is { Code: 1, Reason: "worker_error", Source: "none", Generation: 0 }
            && h.Last.Disposed, "worker failure outranks budget");
        h.DuringExecute = null;
    }

    private static void CheckExternalLines()
    {
        using var h = new Harness("off");
        using var input = new MemoryStream();
        const string statusLine = """{"op":"status"}""";
        string full = statusLine.PadRight(SessionProtocol.MaxInputBytes);
        input.Write(Encoding.UTF8.GetBytes(full + "\r\n" + full + " \n"));
        string wide = """{"op":"find","name":"x"}""".Replace("x", new string('日', 22_000), StringComparison.Ordinal);
        input.Write(Encoding.UTF8.GetBytes(wide + "\n"));
        input.Write(Encoding.UTF8.GetBytes(new string(' ', 3 * SessionProtocol.MaxInputBytes) + "\n"));
        input.Write([0xC3, 0x28, (byte)'\n']);
        input.Write("{"u8);
        input.Write("\n{}\n"u8);
        input.Write("""{"op":"usage"}"""u8);
        input.Write("\n"u8);
        input.Write("""{"op":"map"}"""u8);
        input.Write("\n"u8);
        input.Write(Encoding.UTF8.GetBytes(statusLine));
        input.Position = 0;

        using var output = new MemoryStream();
        Check(SessionProtocol.RunAsync(input, output, h.Session).GetAwaiter().GetResult() == 0, "serve EOF");
        string[] lines = Encoding.UTF8.GetString(output.ToArray()).Split('\n');
        Check(lines.Length == 11 && lines[^1].Length == 0, "one LF response for each request");
        for (int i = 0; i < lines.Length - 1; i++)
        {
            using JsonDocument json = JsonDocument.Parse(lines[i]);
            JsonElement response = json.RootElement;
            Check(response.GetProperty("code").GetInt32() == (i is 0 or 8 or 9 ? 0 : 2),
                $"input frame {i} response code");
            if (i == 7)
                Check(response.GetProperty("reason").GetString() == "invalid_request"
                    && !response.TryGetProperty("totals", out _), "serve rejects usage with its ordinary error envelope");
            if (i is 0 or 9)
            {
                Check(response.GetProperty("workerPid").ValueKind == JsonValueKind.Null
                    && response.GetProperty("cache").GetString() == "off"
                    && response.GetProperty("indexBytes").GetInt64() == 0, "status fields encoded");
            }
        }
        Check(h.Workers.Count == 1 && h.Last.Disposed, "invalid lines start no workers");
    }

    private static void CheckWorkerPipe()
    {
        var command = new WorkerCommand(Map, true, 16 * MiB);
        string request = JsonSerializer.Serialize(command, SessionJsonContext.Default.WorkerCommand) + "\n";
        byte[] wire = Encoding.UTF8.GetBytes(request);
        using var input = new ParentPipe(wire);
        using var output = new FlushedOutput(input.CloseWriter);
        var item = new ResponseItem(new string('日', 50_000), 10);
        WorkerProtocol.RunAsync(input, output, (query, retain, budget, stop) =>
        {
            Check(query == Map && retain && budget == 16 * MiB && !stop.IsCancellationRequested,
                "worker request envelope");
            return new WorkerReply(new Response { Source = "build", Items = [item], Matched = 1 }, 42, true);
        }).GetAwaiter().GetResult();
        byte[] reply = output.ToArray();
        Check(reply.Length > ResponseLimit.MaxResponseBytes && reply[^1] == (byte)'\n', "worker response has no external cap");
        WorkerReply decoded = JsonSerializer.Deserialize(reply.AsSpan(0, reply.Length - 1),
            AgentJsonContext.Default.WorkerReply);
        Check(decoded is { Retained: true, IndexBytes: 42 } && decoded.Result.Items[0] == item,
            "worker reply round trip");

        using var disconnected = new ParentPipe(wire);
        using var silent = new MemoryStream();
        bool canceledWhileExecuting = false;
        WorkerProtocol.RunAsync(disconnected, silent, (_, _, _, stop) =>
        {
            disconnected.CloseWriter();
            canceledWhileExecuting = stop.WaitHandle.WaitOne(TimeSpan.FromSeconds(5));
            return new WorkerReply(new Response(), 0, false);
        }).GetAwaiter().GetResult();
        Check(canceledWhileExecuting && silent.Length == 0, "parent disconnect cancels active worker without a reply");
    }

    private static void Check(bool passed, string check)
    {
        if (!passed)
            throw new InvalidOperationException($"Session self-test failed ({check}).");
    }

    private sealed class Harness : IDisposable
    {
        internal TestTime Clock { get; } = new();
        internal long? Available { get; set; } = 512 * MiB;
        internal int MemoryReads { get; private set; }
        internal List<FakeWorker> Workers { get; } = [];
        internal FakeWorker Last => Workers[^1];
        internal AgentSession Session { get; }
        internal WorkerReply? Reply { get; set; }
        internal Action? DuringExecute { get; set; }

        internal Harness(string cache)
        {
            Session = new AgentSession(cache, 16 * MiB, TimeSpan.FromSeconds(5), Clock, FreeMemory, Spawn);
        }

        private long? FreeMemory()
        {
            MemoryReads++;
            return Available;
        }

        private FakeWorker Spawn()
        {
            Check(Workers.Count == 0 || Last.Disposed, "previous worker is gone before launch");
            var worker = new FakeWorker(this, Workers.Count + 1);
            Workers.Add(worker);
            return worker;
        }

        public void Dispose() => Session.Dispose();
    }

    private sealed class FakeWorker(Harness h, int pid) : IWorker, IWorkerExitStatus
    {
        private bool retained;
        public int Pid { get; } = pid;
        public bool HasExited { get; set; }
        internal bool Disposed { get; private set; }
        internal int AttemptsToRetain { get; private set; }

        public WorkerReply Execute(Request request, bool retain, long budgetBytes)
        {
            Check(!Disposed && !HasExited && budgetBytes == 16 * MiB, "worker execution inputs");
            if (retain)
                AttemptsToRetain++;
            h.DuringExecute?.Invoke();
            if (h.Reply is WorkerReply reply)
                return reply;

            string source = retain ? retained ? "hit" : "build" : "scan";
            retained = retain;
            return new WorkerReply(new Response { Source = source }, retain ? 42 : 0, retain);
        }

        public void Dispose()
        {
            Check(!Disposed, "each worker is disposed only once");
            Disposed = true;
        }
    }

    private sealed class TestTime : TimeProvider
    {
        private long now;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => now;
        internal void Advance(TimeSpan elapsed) => now += elapsed.Ticks;
    }

    private sealed class ParentPipe(byte[] command) : MemoryStream(command)
    {
        private readonly TaskCompletionSource<int> eof = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            Position < Length ? base.ReadAsync(buffer, cancellationToken) : new ValueTask<int>(eof.Task);

        internal void CloseWriter() => eof.TrySetResult(0);
    }

    private sealed class FlushedOutput(Action flushed) : MemoryStream
    {
        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            flushed();
            return base.FlushAsync(cancellationToken);
        }
    }
}
