using Newtonsoft.Json;
using Omnipotent.Services.KlivesWorkoutManager;

namespace Omnipotent.Tests.AuditFixes.KlivesWorkoutManager
{
    public class WorkoutManagerAuditFixTests
    {
        private const string Id = "b459cba5-cd6d-463c-abd6-54f8eafcadcb";

        private DateTime now = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        private readonly List<string> saves = new();

        private WorkoutLedger Ledger(WorkoutLedgerState? state = null) =>
            new(state, json => { saves.Add(json); return Task.CompletedTask; }, () => now);

        private WorkoutLedger Reloaded() => Ledger(JsonConvert.DeserializeObject<WorkoutLedgerState>(saves[^1]));

        [Fact]
        public void OneRepMax_IsFiniteAndNeverFalls_AtAnyRepCount()
        {
            double last = 0;
            for (int reps = 1; reps <= 200; reps++)
            {
                double value = StrengthLevel.CalculateOneRepMax(20, reps);
                Assert.True(double.IsFinite(value) && value >= last - 1e-9, $"{reps} reps gave {value} after {last}");
                Assert.True(value <= 20 * 1.67, $"{reps} reps gave {value}");
                last = value;
            }
            Assert.True(double.IsFinite(StrengthLevel.CalculateOneRepMax(20, int.MaxValue)));
        }

        [Fact]
        public void OneRepMax_KeepsBrzyckiUpToTenReps()
        {
            Assert.Equal(59 * 36.0 / 31.0, StrengthLevel.CalculateOneRepMax(59, 6), 9);
            Assert.Equal(100 * 36.0 / 27.0, StrengthLevel.CalculateOneRepMax(100, 10), 9);
        }

        [Fact]
        public async Task AWorkoutIsClaimedByOneOfManyDeliveries()
        {
            var ledger = Ledger();
            var claims = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() => ledger.TryClaim(Id))));
            Assert.Single(claims, WorkoutClaim.Claimed);
            Assert.Equal(63, claims.Count(c => c == WorkoutClaim.BeingChecked));
        }

        [Fact]
        public async Task AReleasedWorkoutCanBeDeliveredAgain_AnAcceptedOneCannot()
        {
            var ledger = Ledger();
            Assert.Equal(WorkoutClaim.Claimed, ledger.TryClaim(Id));
            await ledger.ReleaseAsync(Id);
            Assert.Empty(saves);
            Assert.Equal(WorkoutClaim.Claimed, ledger.TryClaim(Id));
            await ledger.AcceptAsync(Id);
            Assert.Equal(WorkoutClaim.AlreadyAccepted, ledger.TryClaim(Id.ToUpperInvariant()));
        }

        [Fact]
        public async Task ARestartKeepsPendingAndSeenWorkoutsAndBests()
        {
            var ledger = Ledger();
            ledger.TryClaim(Id);
            await ledger.AcceptAsync(Id);

            ledger = Reloaded();
            Assert.Equal(new[] { Id }, ledger.PendingWorkouts());
            Assert.Equal(WorkoutClaim.AlreadyAccepted, ledger.TryClaim(Id));

            var bests = new Dictionary<string, BestLift>();
            await ledger.PreviousBestAsync("bench", 100, bests, () => Task.FromResult(90.0));
            Assert.True(await ledger.CompleteAsync(Id, bests));

            ledger = Reloaded();
            Assert.Empty(ledger.PendingWorkouts());
            Assert.False(ledger.IsPending(Id));
            Assert.Equal(WorkoutClaim.AlreadyAccepted, ledger.TryClaim(Id));
            Assert.Equal(100, await ledger.PreviousBestAsync("bench", 95, new(), () => throw new Exception("scanned")));
        }

        [Fact]
        public async Task AWorkoutIsCompletedByOneOfTheRunsAnnouncingIt()
        {
            var ledger = Ledger();
            ledger.TryClaim(Id);
            await ledger.AcceptAsync(Id);

            var completed = await Task.WhenAll(Enumerable.Range(0, 64).Select(_ => Task.Run(() => ledger.CompleteAsync(Id, new Dictionary<string, BestLift>()))));
            Assert.Single(completed, true);

            int saved = saves.Count;
            var late = new Dictionary<string, BestLift> { ["bench"] = new BestLift { OneRepMaxKg = 500, ScannedUtc = now } };
            Assert.False(await ledger.CompleteAsync(Id.ToUpperInvariant(), late));
            Assert.Equal(saved, saves.Count);
            Assert.Equal(90, await ledger.PreviousBestAsync("bench", 80, new(), () => Task.FromResult(90.0)));
        }

        [Fact]
        public async Task HistoryIsReadOnlyForAnUnknownBeatenOrOldBest()
        {
            var ledger = Ledger(new WorkoutLedgerState
            {
                Bests = { ["bench"] = new BestLift { OneRepMaxKg = 100, ScannedUtc = now } }
            });
            int scans = 0;
            Task<double> Scan() { scans++; return Task.FromResult(110.0); }

            Assert.Equal(100, await ledger.PreviousBestAsync("bench", 100, new(), Scan));
            Assert.Equal(0, scans);

            // A lift logged while the server was down is not in the stored best: the scan stops a false PR.
            Assert.Equal(110, await ledger.PreviousBestAsync("bench", 105, new(), Scan));
            Assert.Equal(1, scans);

            Assert.Equal(110, await ledger.PreviousBestAsync("squat", 50, new(), Scan));
            Assert.Equal(2, scans);

            now += WorkoutLedger.BestLifetime + TimeSpan.FromMinutes(1);
            Assert.Equal(110, await ledger.PreviousBestAsync("bench", 50, new(), Scan));
            Assert.Equal(3, scans);
        }

        [Fact]
        public async Task TheSameExerciseTwiceInAWorkoutIsScannedOnceAndComparedWithTheFirst()
        {
            var ledger = Ledger();
            var bests = new Dictionary<string, BestLift>();
            int scans = 0;
            Task<double> Scan() { scans++; return Task.FromResult(90.0); }
            Assert.Equal(90, await ledger.PreviousBestAsync("bench", 100, bests, Scan));
            Assert.Equal(100, await ledger.PreviousBestAsync("bench", 95, bests, Scan));
            Assert.Equal(1, scans);
            Assert.Equal(100, bests["bench"].OneRepMaxKg);
        }

        [Theory]
        [InlineData("", null, true)]
        [InlineData(null, "anything", true)]
        [InlineData("s3cret", "s3cret", true)]
        [InlineData("s3cret", "Bearer s3cret", true)]
        [InlineData("Bearer s3cret", "Bearer s3cret", true)]
        [InlineData("s3cret", null, false)]
        [InlineData("s3cret", "", false)]
        [InlineData("s3cret", "S3cret", false)]
        [InlineData("s3cret", "s3cret2", false)]
        public void ASetSecretMustBeInTheHeader(string? secret, string? header, bool allowed) =>
            Assert.Equal(allowed, WorkoutWebhook.IsAuthorised(secret, header));

        [Theory]
        [InlineData("{\"workoutId\":\"" + Id + "\"}", Id)]
        [InlineData("{\"workoutId\":\"../routines/1\"}", null)]
        [InlineData("{\"workoutId\":5}", null)]
        [InlineData("{\"workoutId\":{}}", null)]
        [InlineData("{}", null)]
        [InlineData("[1]", null)]
        [InlineData("null", null)]
        [InlineData("not json", null)]
        [InlineData("", null)]
        [InlineData(null, null)]
        public void OnlyAUuidIsReadAsAWorkoutId(string? body, string? expected) =>
            Assert.Equal(expected, WorkoutWebhook.ReadWorkoutId(body));

        [Fact]
        public void LookupsAreLimitedPerCallerAndOverall_AndTheWindowPasses()
        {
            var limiter = new WebhookLimiter(2, 3, TimeSpan.FromMinutes(10), () => now);
            Assert.True(limiter.TryTake("a"));
            Assert.True(limiter.TryTake("a"));
            Assert.False(limiter.TryTake("a"));
            Assert.True(limiter.TryTake("b"));
            Assert.False(limiter.TryTake("c"));
            now += TimeSpan.FromMinutes(10);
            Assert.True(limiter.TryTake("c"));
        }
    }
}
