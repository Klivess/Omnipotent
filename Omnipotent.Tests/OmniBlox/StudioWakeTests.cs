using System.Diagnostics;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Pipeline;

namespace Omnipotent.Tests.OmniBlox;

/// <summary>The idle control loop looks at once when the owner makes a game ready, and never faster than its least gap.</summary>
public sealed class StudioWakeTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(15);   // well under the 30 s idle pause

    private static async Task<bool> EndsWithin(Task task, TimeSpan limit) => await Task.WhenAny(task, Task.Delay(limit)) == task;

    [Fact]
    public async Task ASignal_EndsTheIdlePause_ButNotBeforeTheLeastGap()
    {
        using var h = new StudioHarness();
        h.Ctx.SignalReady();
        var timer = Stopwatch.StartNew();
        await h.Orchestrator.PauseAsync(worked: false, failed: false, CancellationToken.None).WaitAsync(Soon);
        Assert.True(timer.Elapsed >= Orchestrator.IdleGap - TimeSpan.FromMilliseconds(50), timer.Elapsed.ToString());
    }

    [Fact]
    public async Task ManySignals_CountAsOne()
    {
        using var h = new StudioHarness();
        Parallel.For(0, 100, _ => h.Ctx.SignalReady());
        await h.Orchestrator.PauseAsync(false, false, CancellationToken.None).WaitAsync(Soon);

        using var stop = new CancellationTokenSource();
        var second = h.Orchestrator.PauseAsync(false, false, stop.Token);
        Assert.False(await EndsWithin(second, TimeSpan.FromSeconds(3)));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
    }

    [Fact]
    public async Task ASignal_DoesNotShortenThePauseAfterAFailure()
    {
        using var h = new StudioHarness();
        h.Ctx.SignalReady();
        using var stop = new CancellationTokenSource();
        var pause = h.Orchestrator.PauseAsync(false, failed: true, stop.Token);
        Assert.False(await EndsWithin(pause, TimeSpan.FromSeconds(3)));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pause);
        Assert.True(await h.Ctx.TakeReadyAsync(TimeSpan.Zero, CancellationToken.None));   // kept for the next pass
    }

    [Fact]
    public async Task TheRunningLoop_LooksAgainAsSoonAsItIsSignalled()
    {
        using var h = new StudioHarness();
        h.Llm.Available = false;   // no model work: only the status shows that a pass ran
        h.Ctx.Settings.Enabled = false;
        using var stop = new CancellationTokenSource();
        var loop = Task.Run(() => h.Orchestrator.RunAsync(stop.Token));
        async Task Until(string status)
        {
            var timer = Stopwatch.StartNew();
            while (!h.Orchestrator.Status.StartsWith(status))
            {
                Assert.True(timer.Elapsed < Soon, h.Orchestrator.Status);
                await Task.Delay(20);
            }
        }
        await Until("off");
        h.Ctx.Settings.Enabled = true;
        h.Ctx.SignalReady();
        await Until("model work paused");
        stop.Cancel();
        await loop.WaitAsync(Soon);
    }

    [Fact]
    public async Task TheOwnersActions_Signal_OnceTheChangeIsStored()
    {
        using var h = new StudioHarness(requireApproval: true);
        string id = h.Orchestrator.StartGame();
        async Task Signals(Action act)
        {
            await h.Ctx.TakeReadyAsync(TimeSpan.Zero, CancellationToken.None);
            act();
            Assert.True(await h.Ctx.TakeReadyAsync(TimeSpan.Zero, CancellationToken.None));
        }
        h.Ctx.Update(id, g => { g.Stage = GameStage.Launch; g.NextAttemptUtc = h.Ctx.Clock().AddHours(1); });
        await Signals(() => Approvals.Approve(h.Ctx, id, Approvals.BuildGate));
        Assert.True(h.Game(id).NextAttemptUtc <= h.Ctx.Clock());
        await Signals(() => Approvals.RequestChanges(h.Ctx, h.Orchestrator, id, Approvals.BuildGate, "Wider first jumps.", backToBuild: true));
        await Signals(() => GameActions.AddDirective(h.Ctx, id, "Keep it short."));
        h.Ctx.Update(id, g => g.Paused = true);
        await Signals(() => Orchestrator.Resume(h.Ctx, id));
        Assert.False(h.Game(id).Paused);

        await h.Ctx.TakeReadyAsync(TimeSpan.Zero, CancellationToken.None);
        Assert.Throws<KeyNotFoundException>(() => Approvals.Approve(h.Ctx, "nope", Approvals.BuildGate));
        Assert.False(await h.Ctx.TakeReadyAsync(TimeSpan.Zero, CancellationToken.None));   // nothing stored, nothing signalled
    }
}
