using System.Reflection;
using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Benchmarks;

/// <summary>
/// Klives writes to a Commander whose model call already waits in the AIRouter queue, behind twelve other agents on
/// three slots. Real queue code, a clock of its own and a made-up provider. The time measured is what the queue costs to
/// run; the waits, which are what the change is about, are printed with the digest.
/// </summary>
public sealed class AIRouterMessageWaitBenchmark : IBenchmark
{
    private const int Seeds = 20, Others = 12;
    private List<Run> runs = new();

    public string Name => "airouter/queue/message-behind-a-queued-call";
    public string DataSize => $"{Seeds} messages, {Others + 1} agents on 3 slots, half an hour each";
    public int WarmIterations => 3;
    public Task SetupAsync(string workDirectory) => Task.CompletedTask;
    public Task CleanupAsync() => Task.CompletedTask;

    public Task RunAsync(int iteration)
    {
        runs = Enumerable.Range(1, Seeds).Select(seed => new Run(seed)).ToList();
        foreach (Run run in runs) run.Go();
        return Task.CompletedTask;
    }

    public Task<string> OutputDigestAsync()
    {
        void Print(string what, IEnumerable<double> seconds)
        {
            double[] sorted = seconds.Order().ToArray();
            Console.WriteLine($"  {what,-42} {sorted.Average(),7:F1} s on average, p95 {Harness.Percentile(sorted, 0.95),6:F0} s, longest {sorted[^1],6:F0} s");
        }
        Console.WriteLine($"{Name}:");
        Print("until the call in progress came back", runs.Select(r => r.FirstBack));
        Print("until his message was answered", runs.Select(r => r.Answered));
        Print("the other agents' calls in the queue", runs.SelectMany(r => r.OtherWaits));
        Console.WriteLine($"  prefixes of the other agents still cached: {100.0 * runs.Sum(r => r.Hits) / runs.Sum(r => r.Reusable):F1}%");
        return Task.FromResult($"{runs.Count(r => r.Answered > 0)} messages answered"); // the order may differ, the answers not
    }

    private sealed class Run(int seed)
    {
        private const string Commander = "demiurge-commander-bench";
        private static readonly DateTime Start = new(2026, 12, 23, 18, 0, 0, DateTimeKind.Utc);
        private static readonly TimeSpan Kept = TimeSpan.FromSeconds(300);
        // The version under test may not have it.
        private static readonly MethodInfo? raise = typeof(AIRouterFairUseLimiter).GetMethod("RaiseSession", BindingFlags.Instance | BindingFlags.NonPublic);

        private sealed record Call(string Agent, DateTime AskedAt, bool HasMessage, Task<AIRouterFairUseLease> Lease);

        private readonly Random random = new(seed);
        private readonly PriorityQueue<Action, (DateTime At, int Order)> events = new();
        private readonly List<Call> waiting = new();
        private readonly Dictionary<string, DateTime> sentAt = new();
        private AIRouterFairUseLimiter limiter = null!;
        private DateTime now = Start;
        private DateTime? wroteAt;
        private int order, interactiveTurns;
        private long started;

        public double FirstBack, Answered;
        public int Hits, Reusable;
        public readonly List<double> OtherWaits = new();

        public void Go()
        {
            var meter = new PrefixSurvivalMeter();
            for (int i = 0; i < PrefixSurvivalMeter.MinSamplesToSchedule; i++)
                meter.RecordOutcome($"earlier-{i}", null, 50_000, 0, wasResident: false, outsideCohort: false, TimeSpan.Zero, Start);
            limiter = new AIRouterFairUseLimiter(3, 240, 10_000_000, () => now, Delay, meter);
            limiter.SetMode(AIRouterSchedulerMode.Enforce);
            for (int i = 0; i < Others; i++) { string agent = $"demiurge-agent-{i}"; At(5 * i, () => Ask(agent)); }
            At(1, () => Ask(Commander));
            At(5, Look);
            while (now < Start.AddMinutes(30) || Answered == 0)
            {
                if (now > Start.AddHours(6)) throw new InvalidOperationException("The message was never answered.");
                events.TryDequeue(out var next, out var when);
                if (when.At > now) now = when.At;
                next!();
                Settle();
            }
        }

        private void At(double seconds, Action what) => events.Enqueue(what, (now.AddSeconds(seconds), order++));

        private void Ask(string agent)
        {
            bool commander = agent == Commander, hasMessage = commander && wroteAt != null && Answered == 0;
            if (hasMessage && interactiveTurns == 0) interactiveTurns = 3;
            var cls = commander && interactiveTurns > 0 ? AIRouterWorkClass.Interactive : AIRouterWorkClass.Agent;
            if (cls == AIRouterWorkClass.Interactive) interactiveTurns--;
            waiting.Add(new Call(agent, now, hasMessage,
                limiter.AcquireAsync(50_000, new AIRouterWorkTicket(agent + "#1|m", cls, AIRouterSlotIntent.Turn))));
            // After ten minutes he writes, up to a minute after the Commander's call joined the queue.
            if (commander && wroteAt == null && now > Start.AddMinutes(10) && !waiting[^1].Lease.IsCompleted) At(60 * random.NextDouble(), Write);
        }

        private void Write()
        {
            if (wroteAt != null || !waiting.Any(c => c.Agent == Commander)) return; // it got its slot meanwhile: next time
            wroteAt = now;
            limiter.EngageInteractiveReserve("chat", TimeSpan.FromMinutes(3));
            raise?.Invoke(limiter, new object[] { Commander });
        }

        private void Begin(Call call)
        {
            var lease = call.Lease.GetAwaiter().GetResult();
            if (call.Agent != Commander) OtherWaits.Add((now - call.AskedAt).TotalSeconds);
            bool reusable = sentAt.TryGetValue(call.Agent, out DateTime last), hit = reusable && now - last <= Kept;
            sentAt[call.Agent] = now;
            if (reusable && call.Agent != Commander) { Reusable++; if (hit) Hits++; }
            At((hit ? 0 : 60) + 8 + 20 * random.NextDouble(), () =>
            {
                lease.ReportCacheOutcome(50_000, hit ? 49_000 : 0);
                lease.Dispose();
                if (call.Agent == Commander && wroteAt is { } wrote)
                {
                    if (FirstBack == 0) FirstBack = (now - wrote).TotalSeconds;
                    if (call.HasMessage && Answered == 0) Answered = (now - wrote).TotalSeconds;
                }
                At(1 + 6 * random.NextDouble(), () => Ask(call.Agent));
            });
        }

        /// <summary>What every waiting call does by itself every five seconds: look at the queue again.</summary>
        private void Look() { limiter.SetReofferHeldSlots(true); At(5, Look); }

        /// <summary>A waiting call's own delay never ends here (<see cref="Look"/> stands for it); the limiter's timer does.</summary>
        private Task Delay(TimeSpan span, CancellationToken cancellationToken)
        {
            var done = new TaskCompletionSource();
            if (span != TimeSpan.FromSeconds(5)) At(span.TotalSeconds, done.SetResult);
            return done.Task;
        }

        /// <summary>Starts what the limiter admitted. It hands a lease over on another thread, so its own count says how
        /// many to wait for.</summary>
        private void Settle()
        {
            while (limiter.Describe().TotalAdmitted is var total && total > started)
            {
                List<Call> admitted = new();
                if (!SpinWait.SpinUntil(() => (admitted = waiting.Where(c => c.Lease.IsCompleted).ToList()).Count == total - started, TimeSpan.FromSeconds(30)))
                    throw new TimeoutException("The queue did not hand over a slot.");
                started = total;
                foreach (Call call in admitted) { waiting.Remove(call); Begin(call); }
            }
        }
    }
}
