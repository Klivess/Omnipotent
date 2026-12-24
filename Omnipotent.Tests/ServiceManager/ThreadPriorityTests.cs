using System.Reflection;
using Omnipotent.Service_Manager;
using Omnipotent.Services.KliveAPI.Telemetry;
using Omnipotent.Services.OmniDefence.Fingerprint;

namespace Omnipotent.Tests.ServiceManager;

/// <summary>
/// No thread of this process may run below normal priority. On a full processor such a thread gets no turn for
/// seconds, and every garbage collection, and everyone who needs a lock it holds, waits for it.
/// </summary>
public sealed class ThreadPriorityTests : IDisposable
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"thread-priority-{Guid.NewGuid():N}.db");

    public void Dispose()
    {
        TestSqlitePools.ClearUnder(_dbPath);
        foreach (string suffix in new[] { "", "-wal", "-shm" })
        {
            try { File.Delete(_dbPath + suffix); } catch { }
        }
    }

    [Theory]
    [InlineData(ThreadAnteriority.Low, ThreadPriority.Normal)]
    [InlineData(ThreadAnteriority.Standard, ThreadPriority.Normal)]
    [InlineData(ThreadAnteriority.High, ThreadPriority.AboveNormal)]
    [InlineData(ThreadAnteriority.Critical, ThreadPriority.Highest)]
    public void EveryAnteriority_GivesAtLeastNormalPriority(ThreadAnteriority anteriority, ThreadPriority expected) =>
        Assert.Equal(expected, OmniService.PriorityOf(anteriority));

    [Fact]
    public void TelemetryThreads_RunAtNormalPriority()
    {
        var db = new TelemetryDb(_dbPath);
        db.Migrate();
        using var engine = new ApiTelemetry(new TelemetryOptions(), db);
        using var exemplars = new TelemetryExemplarViews(db, engine.NowMs);
        using var traces = new TelemetryTraceViews(db, engine.NowMs);
        engine.Start();

        Assert.Equal(ThreadPriority.Normal, PriorityOf(engine, "_thread"));
        Assert.Equal(ThreadPriority.Normal, PriorityOf(engine, "_dbThread"));
        Assert.Equal(ThreadPriority.Normal, PriorityOf(exemplars, "_worker"));
        Assert.Equal(ThreadPriority.Normal, PriorityOf(traces, "_worker"));
    }

    [Fact]
    public void FingerprintThread_RunsAtNormalPriority()
    {
        using var engine = new FingerprintEngine(null);
        engine.Start();

        Assert.Equal(ThreadPriority.Normal, PriorityOf(engine, "_thread"));
    }

    private static ThreadPriority PriorityOf(object owner, string field) =>
        ((Thread)owner.GetType().GetField(field, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(owner)!).Priority;
}
