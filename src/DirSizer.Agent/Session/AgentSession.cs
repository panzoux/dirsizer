namespace DirSizer.Agent;

internal sealed class AgentSession(
    string cache,
    long budgetBytes,
    TimeSpan idleTimeout,
    TimeProvider clock,
    Func<long?> availableMemory,
    Func<IWorker> startWorker) : IDisposable
{
    private const long MinimumAvailableBytes = 512L * 1024 * 1024;
    private static readonly TimeSpan PressureInterval = TimeSpan.FromSeconds(5);

    private IWorker? worker;
    private bool workerFailed;
    private bool budgetSuppressed;
    private bool underPressure;
    private long pressureCheckedAt = clock.GetTimestamp();
    private long? answeredAt;
    private long completedBuildAt;
    private long generationCounter;
    private long generation;
    private long indexBytes;

    internal TimeProvider Clock => clock;

    internal TimeSpan TimeUntilCheck()
    {
        if (cache == "off")
            return Timeout.InfiniteTimeSpan;

        long now = clock.GetTimestamp();
        TimeSpan remaining = PressureInterval - clock.GetElapsedTime(pressureCheckedAt, now);
        if (cache == "idle" && answeredAt is long lastAnswer)
        {
            TimeSpan idleRemaining = idleTimeout - clock.GetElapsedTime(lastAnswer, now);
            if (idleRemaining < remaining)
                remaining = idleRemaining;
        }
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    internal void CheckWaiting()
    {
        if (worker is IWorkerExitStatus { HasExited: true })
        {
            StopWorker();
            workerFailed = true;
        }

        long now = clock.GetTimestamp();
        if (cache != "off" && clock.GetElapsedTime(pressureCheckedAt, now) >= PressureInterval
            && CheckPressure())
            StopWorker();

        if (cache == "idle" && answeredAt is long lastAnswer
            && clock.GetElapsedTime(lastAnswer, now) >= idleTimeout)
            StopWorker();
    }

    internal Response Execute(Request request)
    {
        switch (request.Op)
        {
            case "status":
                if (CheckPressure())
                    StopWorker();
                return Status(budgetSuppressed ? "budget" : underPressure ? "pressure" : null);
            case "release":
                budgetSuppressed = false;
                workerFailed = false;
                StopWorker();
                return Status(null);
            default:
                return Search(request);
        }
    }

    internal void SearchResponseWritten()
    {
        if (cache == "idle" && worker is not null)
            answeredAt = clock.GetTimestamp();
    }

    public void Dispose() => StopWorker();

    private Response Search(Request request)
    {
        if (request.Fresh)
        {
            budgetSuppressed = false;
            StopWorker();
        }

        if (workerFailed)
        {
            workerFailed = false;
            return Response.Failure(1, "worker_error");
        }

        bool pressureAtStart = CheckPressure();
        if (pressureAtStart)
            StopWorker();
        bool retain = cache != "off" && !pressureAtStart && !budgetSuppressed;

        WorkerReply reply;
        try
        {
            worker ??= startWorker();
            reply = worker.Execute(request, retain, budgetBytes);
            if (!IsValidReply(reply, retain))
                throw new InvalidDataException("Invalid worker reply.");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException
            or System.ComponentModel.Win32Exception or System.Text.Json.JsonException
            or UnauthorizedAccessException or ArgumentException)
        {
            StopWorker();
            CheckPressure();
            return Response.Failure(1, "worker_error");
        }

        Response result = reply.Result;
        if (reply.Retained)
        {
            if (result.Source is "build" or "update")
            {
                generation = ++generationCounter;
                completedBuildAt = clock.GetTimestamp();
            }
            indexBytes = reply.IndexBytes;
        }
        else
        {
            StopWorker();
            if (result.Code == 0 && result.Reason == "budget")
                budgetSuppressed = true;
        }

        bool pressureAfter = CheckPressure();
        string? reason = result.Reason;
        if (result.Code == 0)
        {
            if (pressureAtStart || (pressureAfter && reply.Retained))
                reason = "pressure";
            else if (budgetSuppressed)
                reason = "budget";
        }

        Response response = result with { Generation = generation, AgeMs = AgeMs(), Reason = reason };
        if (pressureAfter)
            StopWorker();
        return response;
    }

    private bool IsValidReply(WorkerReply reply, bool retain)
    {
        Response result = reply.Result;
        if (result is null || result.V != 1 || result.Items is null || result.Matched < 0 || result.Skipped < 0)
            return false;
        if (reply.Retained)
        {
            return retain && result.Code == 0 && reply.IndexBytes >= 0 && reply.IndexBytes <= budgetBytes
                && (generation == 0 ? result.Source == "build" : result.Source is "hit" or "update" or "build");
        }

        return reply.IndexBytes == 0 && (result.Source switch
        {
            "scan" => result.Code is 0 or 3,
            "none" => result.Code is 1 or 2,
            _ => false
        });
    }

    private SessionStatusResponse Status(string? reason) => new()
    {
        Cache = cache,
        WorkerPid = worker?.Pid,
        IndexBytes = indexBytes,
        Generation = generation,
        AgeMs = AgeMs(),
        Reason = reason,
        Source = "none",
        UpToDate = false
    };

    private long AgeMs() => generation == 0 ? 0 : (long)clock.GetElapsedTime(completedBuildAt).TotalMilliseconds;

    private bool CheckPressure()
    {
        if (cache == "off")
            return false;

        long? available = availableMemory();
        pressureCheckedAt = clock.GetTimestamp();
        underPressure = available is null or < MinimumAvailableBytes;
        return underPressure;
    }

    private void StopWorker()
    {
        IWorker? previous = worker;
        worker = null;
        answeredAt = null;
        generation = 0;
        indexBytes = 0;
        previous?.Dispose();
    }
}

internal interface IWorkerExitStatus
{
    bool HasExited { get; }
}
