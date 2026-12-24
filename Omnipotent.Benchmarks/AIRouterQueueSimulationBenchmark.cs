using System.Reflection;
using System.Text;
using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Benchmarks;

/// <summary>
/// About seven hours of the fleet's calls through a real <see cref="AIRouterFairUseLimiter"/>, on a clock of its own and
/// against a made-up provider: six Commanders that wake every 10 to 15 minutes for 12 turns, one chain of long
/// buffered background readings, captions and short utility questions. The arrivals are generated to look like a busy
/// recorded day; they are not a recording. The time measured is what the queue costs to run. What the queue is for, the
/// waits and the share of reusable prefixes served from cache, is printed with the digest.
/// </summary>
/// <param name="keptSeconds">How long the made-up provider keeps a prefix. On top of that 3% of continuations miss.</param>
public sealed class AIRouterQueueSimulationBenchmark(int keptSeconds) : IBenchmark
{
    private const int Commanders = 6, Wakes = 14, Turns = 12, Readings = 14, CallsPerReading = 6, Captions = 34, Questions = 40;
    private Simulation last = null!;

    public string Name => $"airouter/queue/simulated-day/kept-{keptSeconds}s";
    public string DataSize => $"{Commanders * Wakes * Turns + Readings * CallsPerReading + Captions + Questions:N0} calls on 3 slots";
    public int WarmIterations => 3;

    public Task SetupAsync(string workDirectory) => Task.CompletedTask;

    public Task RunAsync(int iteration)
    {
        last = new Simulation(keptSeconds);
        last.Run();
        return Task.CompletedTask;
    }

    public Task<string> OutputDigestAsync()
    {
        Console.WriteLine($"{Name}: done after {last.Hours:F2} h; {last.ReusableHits}/{last.Reusable} reusable prefixes served from cache"
            + $" ({100.0 * last.ReusableHits / last.Reusable:F1}%)");
        foreach (var (kind, waits) in last.Waits.OrderBy(w => w.Key, StringComparer.Ordinal))
        {
            double[] sorted = waits.Order().ToArray();
            Console.WriteLine($"  {kind,-10} {sorted.Length,5} calls waited {sorted.Average(),8:F1} s on average, p95 {Harness.Percentile(sorted, 0.95),7:F0} s, longest {sorted[^1],7:F0} s");
        }
        // Every version has to serve every call, whatever the order.
        last.Served.Sort(StringComparer.Ordinal);
        return Task.FromResult($"{last.Served.Count} calls, " + Harness.Digest(Encoding.UTF8.GetBytes(string.Join("\n", last.Served))));
    }

    public Task CleanupAsync() => Task.CompletedTask;

    private sealed class Call
    {
        public string Name = "", Key = "", Kind = "";
        public AIRouterWorkClass Class;
        public long PromptTokens = 50_000;
        public bool Buffered, HasPicture;
        public double PrefillSeconds, AnswerSeconds, Luck;
        public Action? Then;

        public readonly CancellationTokenSource Asker = new();
        public DateTime WantedAt;
        public Task<AIRouterFairUseLease> Lease = null!;
        public TaskCompletionSource? Sleep;
        public DateTime LooksAgainAt;
        public int Looks;
    }

    private sealed class Simulation
    {
        private static readonly DateTime Start = new(2026, 12, 18, 13, 28, 0, DateTimeKind.Utc);

        // The version under test may not have these.
        private static readonly MethodInfo? prefillIsOver = typeof(AIRouterFairUseLease).GetMethod("PrefillIsOver", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo? answerIsBuffered = typeof(AIRouterFairUseLease).GetMethod("AnswerIsBuffered", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly PropertyInfo? promptTokens = typeof(AIRouterWorkTicket).GetProperty("PromptTokens", BindingFlags.Instance | BindingFlags.NonPublic);

        private readonly TimeSpan kept;
        private readonly AIRouterFairUseLimiter limiter;
        private readonly object sync = new();
        private readonly PriorityQueue<Action, (DateTime At, int Order)> events = new();
        private readonly List<Call> waiting = new();
        private readonly List<(DateTime Due, TaskCompletionSource Done)> timers = new();
        private readonly Dictionary<string, DateTime> providerCache = new();
        private readonly Queue<Action> wakesDue = new();
        private DateTime now = Start;
        private int order, liveWakes, expected;
        private long started;

        public readonly Dictionary<string, List<double>> Waits = new();
        public readonly List<string> Served = new();
        public int Reusable, ReusableHits;
        public double Hours => (now - Start).TotalHours;

        public Simulation(int keptSeconds)
        {
            kept = TimeSpan.FromSeconds(keptSeconds);
            var meter = new PrefixSurvivalMeter();
            // As in a process that has been up for some minutes: enough outcomes to schedule on, none of which says anything.
            for (int i = 0; i < PrefixSurvivalMeter.MinSamplesToSchedule; i++)
                meter.RecordOutcome($"earlier-{i}", null, 50_000, 0, wasResident: false, outsideCohort: false, TimeSpan.Zero, Start);
            limiter = new AIRouterFairUseLimiter(3, 240, 10_000_000, () => now, Delay, meter);
            limiter.SetMode(AIRouterSchedulerMode.Enforce);
        }

        public void Run()
        {
            expected = Commanders * Wakes * Turns + Readings * CallsPerReading + Captions + Questions;
            var random = new Random(1);
            for (int c = 0; c < Commanders; c++)
            {
                int commander = c;
                At(60 * c + 30 * random.NextDouble(), () => WakeDue(commander, 0));
            }
            At(5, () => Read(0, 0));
            double at = 0;
            for (int i = 0; i < Captions; i++)
            {
                at += -720 * Math.Log(1 - random.NextDouble());
                var caption = new Call { Name = $"caption-{i}", Kind = "caption", Class = AIRouterWorkClass.OneShot, Buffered = true, HasPicture = true, PromptTokens = 3_000, AnswerSeconds = 19 };
                At(at, () => Ask(caption));
            }
            at = 0;
            for (int i = 0; i < Questions; i++)
            {
                at += -600 * Math.Log(1 - random.NextDouble());
                var question = new Call { Name = $"question-{i}", Kind = "question", Class = AIRouterWorkClass.OneShot, Buffered = true, PromptTokens = 350, AnswerSeconds = 4 };
                At(at, () => Ask(question));
            }

            while (Served.Count < expected) Step();
        }

        /// <summary>A wake starts when the queue's own budget for live conversations has room, as Demiurge does it.</summary>
        private void WakeDue(int commander, int wake)
        {
            DateTime due = now;
            wakesDue.Enqueue(() => Turn(commander, wake, 0, due));
        }

        private void StartWakes()
        {
            while (wakesDue.Count > 0 && (limiter.ConversationBudget() is var budget && (budget == 0 || liveWakes < budget)))
            {
                liveWakes++;
                wakesDue.Dequeue()();
                Settle();
            }
        }

        private void Turn(int commander, int wake, int turn, DateTime wantedAt)
        {
            var random = new Random(commander * 100_003 + wake * 1_009 + turn);
            double answer = 3 + 12 * random.NextDouble(), luck = random.NextDouble(), pause = random.NextDouble();
            Ask(new Call
            {
                Name = $"turn-{commander}-{wake}-{turn}", Key = $"commander-{commander}#{wake}", Kind = turn == 0 ? "first turn" : "later turn",
                Class = AIRouterWorkClass.Agent, PrefillSeconds = 10, AnswerSeconds = answer, Luck = luck,
                Then = () =>
                {
                    if (turn + 1 < Turns) { At(1 + 3 * pause, () => Turn(commander, wake, turn + 1, now)); return; }
                    liveWakes--;
                    if (wake + 1 < Wakes) At(600 + 300 * pause, () => WakeDue(commander, wake + 1));
                },
            }, wantedAt);
        }

        private void Read(int reading, int step)
        {
            var random = new Random(900_001 + reading * 1_009 + step);
            double answer = 60 + 360 * random.NextDouble(), luck = random.NextDouble();
            Ask(new Call
            {
                Name = $"reading-{reading}-{step}", Key = $"reading#{reading}", Kind = "background", Class = AIRouterWorkClass.Background,
                Buffered = true, PrefillSeconds = 40, AnswerSeconds = answer, Luck = luck,
                Then = () =>
                {
                    if (step + 1 < CallsPerReading) At(5, () => Read(reading, step + 1));
                    else if (reading + 1 < Readings) At(60, () => Read(reading + 1, 0));
                },
            });
        }

        private void At(double seconds, Action what) => events.Enqueue(what, (now + TimeSpan.FromSeconds(seconds), order++));

        private void Ask(Call call, DateTime? wantedAt = null)
        {
            if (call.Key.Length == 0) call.Key = call.Name;
            call.WantedAt = wantedAt ?? now;
            object ticket = new AIRouterWorkTicket(call.Key, call.Class, AIRouterSlotIntent.Turn);
            if (!call.HasPicture) promptTokens?.SetValue(ticket, (long?)call.PromptTokens);
            lock (sync) waiting.Add(call);
            call.Lease = limiter.AcquireAsync(call.PromptTokens, (AIRouterWorkTicket)ticket, call.Asker.Token);
        }

        private void Begin(Call call)
        {
            AIRouterFairUseLease lease = call.Lease.GetAwaiter().GetResult();
            if (!Waits.TryGetValue(call.Kind, out var waits)) Waits[call.Kind] = waits = new();
            waits.Add((now - call.WantedAt).TotalSeconds);

            bool reusable = providerCache.TryGetValue(call.Key, out DateTime sentAt);
            bool hit = reusable && now - sentAt <= kept && call.Luck >= 0.03;
            providerCache[call.Key] = now;
            if (reusable) { Reusable++; if (hit) ReusableHits++; }

            double prefill = hit ? 0 : call.PrefillSeconds;
            if (call.Buffered) answerIsBuffered?.Invoke(lease, null);
            else At(prefill + 0.5, () => prefillIsOver?.Invoke(lease, null));
            At(prefill + call.AnswerSeconds, () =>
            {
                lease.ReportCacheOutcome(call.PromptTokens, hit ? call.PromptTokens - 1_000 : 0);
                lease.Dispose();
                Served.Add(call.Name);
                call.Then?.Invoke();
            });
        }

        /// <summary>The limiter's delay. A queued call is known by its token; anything else is the limiter's own timer.</summary>
        private Task Delay(TimeSpan span, CancellationToken cancellationToken)
        {
            var done = new TaskCompletionSource();
            lock (sync)
            {
                Call? call = waiting.Find(c => c.Asker.Token == cancellationToken);
                if (call == null) timers.Add((now + span, done));
                else
                {
                    call.LooksAgainAt = now + span;
                    call.Sleep = done;
                    call.Looks++;
                }
            }
            return done.Task;
        }

        /// <summary>Moves to the next moment at which anything happens and does that one thing.</summary>
        private void Step()
        {
            Call? looker = null;
            int timer = -1;
            DateTime next = events.TryPeek(out _, out var first) ? first.At : DateTime.MaxValue;
            lock (sync)
            {
                foreach (Call call in waiting)
                    if (call.LooksAgainAt < next) { next = call.LooksAgainAt; looker = call; }
                for (int i = 0; i < timers.Count; i++)
                    if (timers[i].Due < next) { next = timers[i].Due; timer = i; looker = null; }
            }
            if (next == DateTime.MaxValue) throw new InvalidOperationException("Nothing is left to happen, but calls are still waiting.");
            if (next > now) now = next;

            if (timer >= 0)
            {
                TaskCompletionSource done;
                lock (sync) { done = timers[timer].Done; timers.RemoveAt(timer); }
                done.SetResult(); // the limiter goes on in here
            }
            else if (looker != null)
            {
                int looks = looker.Looks;
                looker.Sleep!.SetResult();
                Until(() => { lock (sync) return looker.Looks != looks || looker.Lease.IsCompleted; });
            }
            else events.Dequeue()();

            Settle();
            StartWakes();
        }

        /// <summary>Starts every call the limiter has admitted. It hands a lease over on another thread, so its own count
        /// says how many to wait for.</summary>
        private void Settle()
        {
            while (limiter.Describe().TotalAdmitted is var total && total > started)
            {
                List<Call> admitted = new();
                Until(() =>
                {
                    lock (sync) admitted = waiting.Where(c => c.Lease is { IsCompleted: true }).ToList();
                    return admitted.Count == total - started;
                });
                started = total;
                lock (sync) waiting.RemoveAll(admitted.Contains);
                foreach (Call call in admitted) Begin(call);
            }
        }

        private static void Until(Func<bool> done)
        {
            if (!SpinWait.SpinUntil(done, TimeSpan.FromSeconds(30))) throw new TimeoutException("The queue did not react to a change.");
        }
    }
}
