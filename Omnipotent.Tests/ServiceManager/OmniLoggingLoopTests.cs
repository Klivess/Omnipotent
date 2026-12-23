using System.Reflection;
using Omnipotent.Logging;

namespace Omnipotent.Tests.ServiceManager;

/// <summary>The log loop sleeps until a message is queued: none may be lost, repeated, reordered or left waiting.</summary>
public sealed class OmniLoggingLoopTests
{
    [Fact]
    public async Task MessagesQueuedBeforeTheLoopStarts_AreAllWritten_InOrder()
    {
        var logger = new OmniLogging();
        for (int i = 0; i < 500; i++) logger.LogStatus("Test", i.ToString(), appearInConsole: false);

        StartLoop(logger);

        await WaitForAsync(logger, 500);
        Assert.Equal(Enumerable.Range(0, 500).Select(i => i.ToString()), logger.overallMessages.Select(m => m.message));
    }

    [Fact]
    public async Task EveryKindOfMessage_WakesAnIdleLoop()
    {
        var logger = new OmniLogging();
        StartLoop(logger);

        await Task.Delay(100);
        var status = logger.LogStatus("Test", "status", appearInConsole: false);
        await WaitForAsync(logger, 1);
        await Task.Delay(100);
        logger.LogError("Test", "error", appearInConsole: false);
        await WaitForAsync(logger, 2);
        await Task.Delay(100);
        logger.LogError("Test", new InvalidOperationException("thrown"), "exception", appearInConsole: false);
        await WaitForAsync(logger, 3);
        await Task.Delay(100);
        logger.UpdateLogMessage(status, "updated");
        await WaitForAsync(logger, 4);

        Assert.Equal(new[] { "status", "error", "exception", "updated" }, logger.overallMessages.Select(m => m.message));
        Assert.Equal(2, logger.TotalErrorsLogged);
    }

    [Fact]
    public async Task ManyWriters_AreEachWrittenOnce_InTheirOwnOrder()
    {
        var logger = new OmniLogging();
        StartLoop(logger);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(writer => Task.Run(async () =>
        {
            for (int i = 0; i < 400; i++)
            {
                logger.LogStatus($"Writer {writer}", i.ToString(), appearInConsole: false);
                if (i % 50 == 0) await Task.Delay(1); // lets the loop fall asleep between bursts
            }
        })));

        await WaitForAsync(logger, 3200);
        foreach (var writer in logger.overallMessages.GroupBy(m => m.serviceName))
            Assert.Equal(Enumerable.Range(0, 400).Select(i => i.ToString()), writer.Select(m => m.message));
    }

    [Fact]
    public async Task OneMessageAtATime_IsNeverLeftWaitingForTheNext()
    {
        var logger = new OmniLogging();
        StartLoop(logger);
        for (int i = 1; i <= 2000; i++)
        {
            logger.LogStatus("Test", i.ToString(), appearInConsole: false);
            await WaitForAsync(logger, i);
        }
    }

    [Fact]
    public async Task AFailingSubscriber_DoesNotStopTheLoop()
    {
        var logger = new OmniLogging();
        logger.OnLogMessage += (_, message) => { if (message.message == "bad") throw new InvalidOperationException(); };
        StartLoop(logger);
        logger.LogStatus("Test", "bad", appearInConsole: false);
        await Task.Delay(50);
        logger.LogStatus("Test", "good", appearInConsole: false);
        await WaitForAsync(logger, 1);
        Assert.Equal("good", Assert.Single(logger.overallMessages).message);
    }

    private static void StartLoop(OmniLogging logger) =>
        _ = Task.Run(() => (Task)typeof(OmniLogging).GetMethod("BeginLogLoop", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(logger, null)!);

    private static async Task WaitForAsync(OmniLogging logger, int count)
    {
        for (var until = DateTime.UtcNow.AddSeconds(10); logger.overallMessages.Count < count && DateTime.UtcNow < until;) await Task.Yield();
        Assert.Equal(count, logger.overallMessages.Count);
    }
}
