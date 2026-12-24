using System.Text;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Benchmarks;

/// <summary>A Steward's event log of about 190 MB: 60,000 events, one a minute, 3 KB of payload each.</summary>
public abstract class EventLogBenchmark : IBenchmark
{
    protected const string Steward = "bench";
    protected const int Events = 60_000;
    protected static readonly DateTime End = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
    protected StewardEventLogStore Store = null!;
    protected string Output = "";

    public abstract string Name { get; }
    public virtual string DataSize => $"{Events:N0} events, about 190 MB";
    public virtual int WarmIterations => 10;

    public Task SetupAsync(string workDirectory)
    {
        OmniPaths.GlobalPaths.DemiurgeDirectory = workDirectory;
        Store = new StewardEventLogStore(_ => { });
        string payload = JsonConvert.SerializeObject(new { output = new string('p', 3_000) });
        using var file = new StreamWriter(Path.Combine(workDirectory, "EventLog", Steward + ".log.jsonl"), false, new UTF8Encoding(false));
        for (int i = 0; i < Events; i++)
            file.Write(JsonConvert.SerializeObject(new StewardEvent
            {
                Sequence = i + 1, EventID = i.ToString("x32"), StewardID = Steward, WakeID = (i / 40).ToString("x32"),
                AgentID = "commander", Author = "commander", Timestamp = End.AddMinutes(i - Events),
                Type = i % 40 == 39 ? StewardEventTypes.WakeCompleted : i % 2 == 0 ? StewardEventTypes.ToolCall : StewardEventTypes.ToolResult,
                Text = "event " + i, ToolName = "bash", ToolCallId = "call-" + i / 2, PayloadJson = payload,
            }) + "\r\n");
        // To disk now, or the first append being timed would have to write all of it.
        file.Flush();
        ((FileStream)file.BaseStream).Flush(flushToDisk: true);
        return Task.CompletedTask;
    }

    public abstract Task RunAsync(int iteration);
    public Task<string> OutputDigestAsync() => Task.FromResult(Harness.Digest(Encoding.UTF8.GetBytes(Output)));
    public Task CleanupAsync() => Task.CompletedTask;
}

/// <summary>query_events and the history export over the last <paramref name="hours"/> hours. Cold includes building the time index.</summary>
public sealed class EventLogRangeBenchmark(int hours) : EventLogBenchmark
{
    public override string Name => $"data/demiurge/event-log-range-{hours}h";

    public override Task RunAsync(int iteration)
    {
        var text = new StringBuilder();
        foreach (var e in Store.EnumerateRange(Steward, End.AddHours(-hours), End)) text.Append(e.Sequence).Append(' ').Append(e.Text).Append('\n');
        Output = text.ToString();
        return Task.CompletedTask;
    }
}

/// <summary>Restart recovery of one wake whose outcome is already in the log, so nothing is appended.</summary>
public sealed class EventLogWakeRecoveryBenchmark : EventLogBenchmark
{
    public override string Name => "data/demiurge/event-log-wake-recovery";

    public override Task RunAsync(int iteration)
    {
        Output = StewardWakeRecovery.RecordInterruption(Store, Steward, (Events / 40 - 1).ToString("x32"), "commander");
        return Task.CompletedTask;
    }
}
