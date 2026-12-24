using System.Collections.Concurrent;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.Demiurge;

/// <summary>A tool call that takes too long is named in the log with the step it is in and the lock it waits for.</summary>
[Collection("DemiurgeSerial")]
public sealed class StewardToolCallWatchTests
{
    private const long Minute = 60_000;
    private readonly ConcurrentQueue<string> lines = new();

    private StewardToolCallWatch NewWatch() => new(lines.Enqueue, start: false);

    private static void Until(Func<bool> done) => Assert.True(SpinWait.SpinUntil(done, TimeSpan.FromSeconds(20)), "it never happened");

    [Fact]
    public void ACall_IsLoggedAtTwoMinutes_AndThenEveryTen()
    {
        var watch = NewWatch();
        long now = Environment.TickCount64;
        using (watch.Begin("web_fetch", "secret-steward"))
        {
            StewardToolCallWatch.Next("the tool itself");
            watch.Check(now + Minute);
            Assert.Empty(lines);

            watch.Check(now + 2 * Minute + 5_000);
            string line = Assert.Single(lines);
            Assert.Contains("web_fetch", line);
            Assert.Contains("the tool itself", line);
            Assert.Contains("waits for no", line);
            Assert.DoesNotContain("secret-steward", line);

            watch.Check(now + 11 * Minute);
            Assert.Single(lines);
            watch.Check(now + 13 * Minute);
            Assert.Equal(2, lines.Count);
        }
        watch.Check(now + 60 * Minute);
        Assert.Equal(2, lines.Count);
        Assert.Null(StewardToolCallWatch.Current);
    }

    [Fact]
    public async Task ACallWaitingForTheEventLog_SaysWhoHoldsIt_AndTheWatcherDoesNotWait()
    {
        var watch = NewWatch();
        var store = new StewardEventLogStore(_ => { });
        string steward = "watch-" + Guid.NewGuid().ToString("N");
        using var inside = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        store.EventAppended += _ => { inside.Set(); release.Wait(TimeSpan.FromSeconds(30)); };
        StewardToolCallWatch.Call? waiting = null;
        Task Append(string tool, Action<StewardToolCallWatch.Call> begun) => Task.Factory.StartNew(() =>
        {
            using var call = watch.Begin(tool, steward);
            begun(call);
            store.Append(new StewardEvent { StewardID = steward, Type = StewardEventTypes.ToolCall, Text = "private text" });
        }, TaskCreationOptions.LongRunning);

        var first = Append("first_tool", _ => { });
        Task second;
        try
        {
            Assert.True(inside.Wait(TimeSpan.FromSeconds(20)));
            second = Append("second_tool", call => waiting = call);
            Until(() => waiting?.Waiting != null);

            watch.Check(Environment.TickCount64 + 3 * Minute);

            string blocked = Assert.Single(lines, x => x.Contains("a call of second_tool has been"));
            Assert.Contains("Step: event append", blocked);
            Assert.Contains("for the event log lock, held for", blocked);
            Assert.Contains("by Append in a call of first_tool", blocked);
            Assert.Contains("Other overdue calls: 1, of 0 other Steward(s): 1 in publish.", blocked);
            Assert.Contains("Step: publish", Assert.Single(lines, x => x.Contains("a call of first_tool has been")));
            Assert.DoesNotContain(lines, x => x.Contains("private text") || x.Contains(steward));
        }
        finally { release.Set(); }
        await Task.WhenAll(first, second);
        Assert.Null(waiting!.Waiting);
        Assert.Equal(2, store.GetLastSequence(steward));
    }

    [Fact]
    public void AStepInsideAnother_GivesItBack_InWhicheverOrderTheyEnd()
    {
        using var call = NewWatch().Begin("x", "s");
        StewardToolCallWatch.Next("the tool itself");
        var outer = call.Now;
        using (StewardToolCallWatch.During("event append"))
        {
            using (StewardToolCallWatch.During("publish")) Assert.Equal("publish", call.Now.Name);
            Assert.Equal("event append", call.Now.Name);
        }
        Assert.Same(outer, call.Now);

        var one = StewardToolCallWatch.During("one");
        var two = StewardToolCallWatch.During("two");
        one.Dispose();
        Assert.Equal("two", call.Now.Name);
        two.Dispose();
        Assert.Same(outer, call.Now);
    }

    [Fact]
    public async Task AWakeStartedFromACall_IsNotPartOfIt()
    {
        using var call = NewWatch().Begin("x", "s");
        await Task.Run(() =>
        {
            Assert.Same(call, StewardToolCallWatch.Current);
            StewardToolCallWatch.LeaveCall();
            StewardToolCallWatch.Next("something else");
            Assert.Null(StewardToolCallWatch.Current);
        });
        Assert.Same(call, StewardToolCallWatch.Current);
        Assert.Equal("before dispatch", call.Now.Name);
    }

    [Fact]
    public async Task TheLock_IsTheMonitorOfItself()
    {
        var gate = new WatchedLock("test lock");
        int count = 0;
        await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(() =>
        {
            for (int n = 0; n < 2_000; n++)
                // A plain lock on it and its own way in keep each other out.
                if (i % 2 == 0) lock (gate) count++;
                else using (gate.Enter()) count++;
        })));
        Assert.Equal(16_000, count);

        using (gate.Enter("outer"))
        {
            using (gate.Enter("inner")) Assert.Equal("inner", gate.HeldBy!.Doing);
            Assert.Equal("outer", gate.HeldBy!.Doing);
            // A thread of its own: a task waited for here may run on this thread, which may take the lock again.
            bool taken = true;
            var other = new Thread(() => taken = Monitor.TryEnter(gate));
            other.Start();
            other.Join();
            Assert.False(taken);
        }
        Assert.Throws<InvalidOperationException>((Action)(() => { using (gate.Enter()) throw new InvalidOperationException(); }));
        Assert.Null(gate.HeldBy);
        Assert.False(Monitor.IsEntered(gate));
    }
}
