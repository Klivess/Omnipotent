using Omnipotent.Data_Handling;
using Omnipotent.Services.Stratum;
using Omnipotent.Tests.AuditFixes.R02KliveAgent;
using StratumService = Omnipotent.Services.Stratum.Stratum;

namespace Omnipotent.Tests.Stratum;

/// <summary>Cancel reaches the engineer's model call, and the turn ends as cancelled with its project free again.</summary>
public sealed class StratumTurnCancelTests
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task CancellingDuringAModelCall_EndsTheTurnAtOnce_AsCancelled()
    {
        using var bench = await AgentBench.StartAsync("v1");
        string root = Directory.CreateTempSubdirectory("stratum-cancel-").FullName;
        var stratum = new StratumService { serviceID = "stratum" };
        stratum.ReplaceDataManager(bench.Manager);
        AgentBench.Active(stratum);
        void Give(string property, object value) => typeof(StratumService).GetProperty(property)!.SetValue(stratum, value);
        var storage = new StratumStorage(_ => { }, root);
        storage.Load();
        var timeline = new StratumTimelineStore(_ => { });
        var manager = new StratumAgentManager(stratum, new StratumRunStore(_ => { }));
        Give(nameof(StratumService.Storage), storage);
        Give(nameof(StratumService.Timeline), timeline);
        Give(nameof(StratumService.AgentManager), manager);
        var turns = new StratumEngineerTurnRunner(stratum, timeline);
        var project = storage.CreateProject("owner", "Bracket", "a bracket");
        try
        {
            var asked = bench.Model.NeverAnswers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var run = turns.StartTurn(project, "owner", "make it");
            var work = manager.GetLiveRun(run.RunID)!.RunTask!;
            await Task.WhenAny(asked.Task, work).WaitAsync(Limit);
            Assert.True(asked.Task.IsCompleted, run.ErrorMessage);

            manager.CancelRun(run.RunID);
            await work.WaitAsync(Limit);   // the model never answers, so before this the turn never ended

            Assert.Equal(StratumRunStatus.Rejected, run.Status);
            Assert.Null(timeline.GetMeta(project.ProjectID).ActiveTurnID);
            var last = timeline.ReadSince(project.ProjectID, 0).Last();
            Assert.Equal(StratumTimelineEventTypes.TurnCancelled, last.Type);

            // The project takes the next message, which starts a session of its own.
            bench.Model.NeverAnswers = null;
            bench.Model.Say("Done.");
            var next = turns.StartTurn(project, "owner", "again");
            await manager.GetLiveRun(next.RunID)!.RunTask!.WaitAsync(Limit);
            Assert.True(next.Status == StratumRunStatus.Completed, next.ErrorMessage);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
            try { Directory.Delete(Path.Combine(OmniPaths.GetPath(OmniPaths.GlobalPaths.StratumRunsDirectory), project.ProjectID), true); } catch { }
            string conversations = OmniPaths.GetPath(OmniPaths.GlobalPaths.StratumConversationsDirectory);
            if (Directory.Exists(conversations))
                foreach (string file in Directory.GetFiles(conversations, project.ProjectID + "*")) File.Delete(file);
        }
    }
}
