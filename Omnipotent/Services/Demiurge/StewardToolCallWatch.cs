using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Omnipotent.Services.Demiurge
{
    /// <summary>
    /// Says where an agent's tool call is stuck.
    ///
    /// On 20 and 23 December calls of several Stewards stood still for up to two hours and went on together,
    /// one of them a shell command with a limit of 120 seconds. Nothing recorded whether they stood in the
    /// tool or in the bookkeeping around it. Each call now keeps the step it is in, in memory, and one that
    /// has run for two minutes is logged with that step, the lock it waits for and who holds it.
    ///
    /// The log line holds the tool's name and names from this code only: no arguments, results or Stewards.
    /// The watcher has a thread of its own and takes none of the locks it reports on, so it still
    /// speaks when they are what is stuck. The service log writes on the thread pool, though: with every
    /// pool thread blocked the line shows only once one is free, and a restart before that loses it.
    /// </summary>
    public sealed class StewardToolCallWatch : IDisposable
    {
        internal static readonly TimeSpan OverdueAfter = TimeSpan.FromMinutes(2);
        internal static readonly TimeSpan RepeatAfter = TimeSpan.FromMinutes(10);
        private static readonly TimeSpan Period = TimeSpan.FromSeconds(5);
        private static readonly AsyncLocal<Call?> current = new();

        private readonly ConcurrentDictionary<Call, bool> calls = new();
        private readonly Action<string> log;
        private readonly ManualResetEventSlim stopped = new();

        public StewardToolCallWatch(Action<string> log, bool start = true)
        {
            this.log = log ?? (_ => { });
            if (start) new Thread(Run) { IsBackground = true, Name = "Demiurge_ToolCallWatch" }.Start();
        }

        /// <summary>The call the running code belongs to, if any.</summary>
        internal static Call? Current => current.Value is { Ended: false } call ? call : null;

        /// <summary>A wake started from inside a tool call is not part of that call.</summary>
        internal static void LeaveCall() => current.Value = null;

        internal Call Begin(string toolName, string stewardID)
        {
            var call = new Call(this, toolName, stewardID);
            calls[call] = true;
            current.Value = call;
            return call;
        }

        /// <summary>The running call goes on to its next step.</summary>
        internal static void Next(string step)
        {
            if (Current is { } call) call.Now = new Step(step, null);
        }

        /// <summary>A step inside the running one, which is taken up again when this ends.</summary>
        internal static Inner During(string step)
        {
            if (Current is not { } call) return default;
            var inner = new Step(step, call.Now);
            call.Now = inner;
            return new Inner(call, inner);
        }

        internal sealed class Step(string name, Step? outer)
        {
            public readonly string Name = name;
            public readonly Step? Outer = outer;
            public readonly long Since = Environment.TickCount64;
            public volatile bool Ended;
        }

        internal readonly struct Inner(Call? call, Step? step) : IDisposable
        {
            public void Dispose()
            {
                if (call == null || step == null) return;
                step.Ended = true;
                // Two at once in one call can end in either order.
                var back = step.Outer!;
                while (back.Ended && back.Outer != null) back = back.Outer;
                Interlocked.CompareExchange(ref call.Now, back, step);
            }
        }

        internal sealed record Wait(WatchedLock On, long Since);

        internal sealed class Call(StewardToolCallWatch owner, string toolName, string stewardID) : IDisposable
        {
            public readonly string ToolName = toolName;
            public readonly string StewardID = stewardID;
            public readonly long Since = Environment.TickCount64;
            public volatile Step Now = new("before dispatch", null);
            public volatile Wait? Waiting;
            public volatile bool Ended;
            public long? LoggedAt; // the watcher's own

            public void Dispose()
            {
                if (Ended) return;
                Ended = true;
                owner.calls.TryRemove(this, out _);
                if (ReferenceEquals(current.Value, this)) current.Value = null;
            }
        }

        private void Run()
        {
            while (!stopped.Wait(Period))
                try { Check(Environment.TickCount64); }
                catch { /* watching must never take anything down */ }
        }

        /// <summary><paramref name="now"/> is on the clock of <see cref="Environment.TickCount64"/>.</summary>
        internal void Check(long now)
        {
            List<Call>? overdue = null;
            foreach (var (call, _) in calls)
                if (now - call.Since >= OverdueAfter.TotalMilliseconds && !call.Ended) (overdue ??= new()).Add(call);
            if (overdue == null) return;
            foreach (var call in overdue)
            {
                if (call.LoggedAt is { } last && now - last < RepeatAfter.TotalMilliseconds) continue;
                call.LoggedAt = now;
                log(Describe(call, overdue, now));
            }
        }

        private static string Describe(Call call, List<Call> overdue, long now)
        {
            var step = call.Now;
            string text = $"Demiurge: a call of {call.ToolName} has been running for {Seconds(now - call.Since)}. "
                + $"Step: {step.Name}, for {Seconds(now - step.Since)}. ";
            if (call.Waiting is { } wait)
            {
                text += $"It has waited {Seconds(now - wait.Since)} for the {wait.On.Name}, ";
                text += wait.On.HeldBy is { } holder
                    ? $"held for {Seconds(now - holder.Since)} by {holder.Doing}{(holder.ToolName == null ? "" : $" in a call of {holder.ToolName}")}. "
                    : "which nobody is seen to hold. ";
            }
            else text += "It waits for no state, event log or shared index lock. ";

            var others = overdue.Where(x => x != call).ToList();
            if (others.Count == 0) return text + "No other call is overdue.";
            int stewards = others.Select(x => x.StewardID).Where(x => x != call.StewardID).Distinct(StringComparer.Ordinal).Count();
            return text + $"Other overdue calls: {others.Count}, of {stewards} other Steward(s): "
                + string.Join(", ", others.GroupBy(x => x.Now.Name).OrderByDescending(x => x.Count()).Select(x => $"{x.Count()} in {x.Key}")) + ".";
        }

        private static string Seconds(long ms) => $"{Math.Max(0, ms) / 1000} s";

        public void Dispose() => stopped.Set();
    }

    /// <summary>
    /// A lock that knows who holds it and lets a waiting tool call say that it waits. It is the monitor of
    /// this object and nothing more: the same thread may take it again.
    /// </summary>
    internal sealed class WatchedLock(string name)
    {
        internal sealed class Holder(string doing, string? toolName)
        {
            public readonly string Doing = doing;
            public readonly string? ToolName = toolName;
            public long Since;
        }

        public readonly string Name = name;
        private volatile Holder? holder;

        public Holder? HeldBy => holder;

        public Held Enter([CallerMemberName] string doing = "")
        {
            var call = StewardToolCallWatch.Current;
            // Made before the lock is taken, so that nothing can fail between taking it and handing it over.
            var next = new Holder(doing, call?.ToolName);
            if (call == null) Monitor.Enter(this);
            else if (!Monitor.TryEnter(this))
            {
                var wait = new StewardToolCallWatch.Wait(this, Environment.TickCount64);
                call.Waiting = wait;
                try { Monitor.Enter(this); }
                finally { Interlocked.CompareExchange(ref call.Waiting, null, wait); }
            }
            var outer = holder;
            next.Since = outer?.Since ?? Environment.TickCount64;
            holder = next;
            return new Held(this, outer);
        }

        internal readonly struct Held(WatchedLock owner, Holder? outer) : IDisposable
        {
            public void Dispose()
            {
                owner.holder = outer;
                Monitor.Exit(owner);
            }
        }
    }
}
