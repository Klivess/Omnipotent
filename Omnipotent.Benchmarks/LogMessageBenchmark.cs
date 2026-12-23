using System.Reflection;
using System.Text;
using Omnipotent.Logging;

namespace Omnipotent.Benchmarks;

/// <summary>From a service logging a line to the idle log loop handling it.</summary>
public sealed class LogMessageBenchmark : IBenchmark
{
    private readonly OmniLogging logger = new();
    private TaskCompletionSource handled = null!;
    private int logged;

    public string Name => "core/logging/message-to-loop";
    public string DataSize => "one message at a time to an idle loop";
    public int WarmIterations => 200;

    public async Task SetupAsync(string workDirectory)
    {
        logger.OnLogMessage += (_, _) => handled.TrySetResult();
        _ = Task.Run(() => (Task)typeof(OmniLogging).GetMethod("BeginLogLoop", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(logger, null)!);
        await Task.Delay(100);
    }

    public Task RunAsync(int iteration)
    {
        handled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        logged++;
        logger.LogStatus("Benchmark", $"message {iteration}", appearInConsole: false);
        return handled.Task;
    }

    public async Task<string> OutputDigestAsync()
    {
        while (logger.overallMessages.Count < logged) await Task.Delay(1);
        return Harness.Digest(Encoding.UTF8.GetBytes(string.Join('\n', logger.overallMessages.Select(m => m.message))));
    }

    public Task CleanupAsync() => Task.CompletedTask;
}
