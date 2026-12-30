using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Stimulus;
using Omnipotent.Services.KliveAgent;
using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>What an agent knows when it wakes: what it wrote down for itself, what is newest, and nothing that is over.</summary>
    public class WakingBriefTests : IDisposable
    {
        private static readonly DateTime Now = new(2026, 12, 30, 12, 0, 0, DateTimeKind.Utc);
        private readonly string folder = Path.Combine(Path.GetTempPath(), "waking-brief-" + Guid.NewGuid().ToString("N"));
        private readonly StewardRuntimeStateStore store;

        public WakingBriefTests() => store = new StewardRuntimeStateStore(_ => { }, folder);
        public void Dispose() { if (Directory.Exists(folder)) Directory.Delete(folder, true); }

        // ── the hand-over ──

        [Fact]
        public void AnAgentIsAskedOnceShortlyBeforeItsConversationIsFull_AndItsAnswerIsCarriedOver()
        {
            var note = new StewardHandoverNote();
            note.Hear("HANDOVER: too early to count");
            Assert.Null(note.Ask(176_000, 208_000));
            Assert.Contains("HANDOVER:", note.Ask(177_000, 208_000));
            Assert.Null(note.Ask(180_000, 208_000));

            note.Hear("Clicking save. HANDOVER: form filled up to step 3 on https://example.com/form; next press Continue.");
            note.Hear("");
            note.Hear("Continue is pressed.");
            string resume = StewardWorkSliceBoundary.ResumeSummary("full", new[] { "browser" }, "browser", "clicked", "Continue is pressed.", note);
            Assert.Contains("form filled up to step 3 on https://example.com/form; next press Continue.", resume);
            Assert.DoesNotContain("too early", resume);
            Assert.Contains("clicked", resume);
        }

        [Fact]
        public void AnAnswerWithoutTheWordCountsToo_AndNoLimitMeansNoQuestion()
        {
            var note = new StewardHandoverNote();
            Assert.Null(note.Ask(999_999, 0));
            note.Ask(900_000, 1_000_000);
            note.Hear("I was filling in the address.");
            note.Hear("Typing the postcode.");
            Assert.Equal("I was filling in the address.", note.Text);
        }

        // ── facts, warnings and alarms ──

        [Fact]
        public void TheNewestFactsAreShownFirst_AndHowManyThereAre()
        {
            for (int i = 0; i < 40; i++)
                store.UpsertVerifiedFact("s", new StewardVerifiedFact { Key = $"fact{i:00}", Value = "v", VerifiedAt = Now.AddHours(-40 + i) }, nowUtc: Now);
            string brief = store.DescribeForWake("s", Now);
            Assert.Contains("32 newest of 40", brief);
            Assert.True(brief.IndexOf("fact39", StringComparison.Ordinal) < brief.IndexOf("fact08", StringComparison.Ordinal));
            Assert.DoesNotContain("fact07", brief);
        }

        [Fact]
        public void AWarningIsGoneAfterADay_UnlessItsRetryIsStillToCome()
        {
            store.RecordDependencyHealth("s", "klivemail", false, "SendFailed", "The mail server said no.", nowUtc: Now);
            Assert.Contains("The mail server said no.", store.DescribeForWake("s", Now.AddHours(23)));
            Assert.Contains("health: Degraded", store.DescribeForWake("s", Now.AddHours(23)));
            string later = store.DescribeForWake("s", Now.AddHours(25));
            Assert.DoesNotContain("The mail server said no.", later);
            Assert.Contains("health: Healthy", later);

            store.RecordDependencyHealth("s", "llm-provider", false, "Quota", "Closed until Friday.", Now.AddDays(3), nowUtc: Now);
            Assert.Contains("Closed until Friday.", store.DescribeForWake("s", Now.AddHours(25)));
        }

        [Fact]
        public void AnAlarmIsOverOnceTheAgentWorkedAgain()
        {
            var alarm = new StewardWakeTrigger { Payload = StewardWatchdog.AlarmPrefix + " No action for 40 minutes.", Kind = StewardWakeTriggerKind.Recovery, CreatedAt = Now };
            var state = new StewardRuntimeState { StewardID = "s" };
            StewardWakeTriggerApplicability Check() => StewardRuntimeStateStore.EvaluateApplicability(alarm, state, Now.AddHours(5));
            Assert.Equal(StewardWakeTriggerApplicability.Applicable, Check());
            state.Checkpoint.LastSuccessfulAction = new StewardActionCheckpoint { RecordedAt = Now.AddMinutes(1) }; // the wake it stopped, still ending
            Assert.Equal(StewardWakeTriggerApplicability.Applicable, Check());
            state.Checkpoint.LastSuccessfulAction.RecordedAt = Now.AddMinutes(30);
            Assert.Equal(StewardWakeTriggerApplicability.Stale, Check());
            alarm.Payload = "Klives wrote about the watchdog";
            Assert.Equal(StewardWakeTriggerApplicability.Applicable, Check());
        }

        [Fact]
        public void AWorkersLongResumeNoteDoesNotCrowdOutWhatTheCommanderNeeds()
        {
            store.SetAgentResumeAction("s", "writer", new StewardResumeAction { Kind = "work-slice", Summary = new string('x', 5_000) }, nowUtc: Now);
            Assert.True(store.DescribeForWake("s", Now).Length < 1_200);
            Assert.Equal(5_000, store.Get("s").Checkpoint.AgentResumeActions["writer"].Summary.Length);
        }

        // ── timers ──

        [Fact]
        public void TimersDueWithinADayAreListed_SoonestFirst()
        {
            StimulusHookRecord Timer(string id, string spec, string purpose, string wakes = "commander", bool on = true) => new()
            { HookID = id, SourceKind = "timer", SourceSpecJson = spec, RecognitionCriterion = purpose, DestinationAgentID = wakes, Enabled = on, CreatedAt = Now.AddDays(-2) };
            var hooks = new[]
            {
                Timer("a", "{\"intervalSeconds\":86400,\"firstRunUtc\":\"2026-12-20T18:00:00Z\"}", "Post the evening picture"),
                Timer("b", "{\"intervalSeconds\":21600,\"firstRunUtc\":\"2026-12-30T14:30:00Z\"}", "Check   the\nreplies", "writer"),
                Timer("c", "{\"intervalSeconds\":600}", "Look at the queue"),
                Timer("d", "{\"intervalSeconds\":604800,\"firstRunUtc\":\"2027-01-02T09:00:00Z\"}", "Weekly report"),
                Timer("e", "{\"intervalSeconds\":3600}", "Switched off", on: false),
                Timer("f", "{\"firstRunUtc\":\"soon\"}", "Unreadable"),
                new StimulusHookRecord { HookID = "g", SourceKind = "email", RecognitionCriterion = "Mail" },
            };
            string[] lines = UpcomingTimers.Describe(hooks, Now).Split('\n', StringSplitOptions.TrimEntries);
            Assert.Equal(3, lines.Length);
            Assert.Equal("- every 10 minutes: Look at the queue", lines[0]);
            Assert.Contains("14:30", lines[1]); Assert.Contains("then every 6 hours (wakes writer): Check the replies", lines[1]);
            Assert.Contains("18:00", lines[2]); Assert.Contains("then every day: Post the evening picture", lines[2]);
            Assert.DoesNotContain("wakes", UpcomingTimers.Describe(hooks, Now, "writer"));
            Assert.Single(UpcomingTimers.Describe(hooks, Now, "writer").Split('\n'));
            Assert.Equal("", UpcomingTimers.Describe(hooks, Now, "nobody"));
        }

        [Fact]
        public void NothingChangesInTheListUntilATimerGoesOff()
        {
            var hooks = new[] { new StimulusHookRecord { SourceKind = "timer", SourceSpecJson = "{\"intervalSeconds\":7200}", RecognitionCriterion = "x", CreatedAt = Now.AddMinutes(-30) } };
            Assert.Equal(UpcomingTimers.Describe(hooks, Now), UpcomingTimers.Describe(hooks, Now.AddMinutes(80)));
            Assert.NotEqual(UpcomingTimers.Describe(hooks, Now), UpcomingTimers.Describe(hooks, Now.AddMinutes(95)));
        }

        // ── what Klives already said ──

        private static StewardEvent Asked(int daysAgo, string text) => new() { Type = StewardEventTypes.HumanAssistanceRequested, Timestamp = Now.AddDays(-daysAgo), Text = "Human assistance requested: " + text };
        private static StewardEvent Said(int daysAgo, string text) => new() { Type = StewardEventTypes.KlivesMessage, Timestamp = Now.AddDays(-daysAgo), Text = text };

        [Fact]
        public void TheSameRequestInOtherWordsFindsHisAnswer()
        {
            var events = new[]
            {
                Asked(9, "Verify the Pinterest business login by entering the SMS code sent to the phone number ending 41"),
                Said(8, "No, leave Pinterest alone."),
                Asked(3, "Upload a passport scan for the Payoneer identity check"),
            };
            var found = StewardAskedBefore.Find(events, "Enter SMS code for Pinterest business login (phone number ending 41)", Now);
            Assert.Equal("No, leave Pinterest alone.", found!.Value.Answer!.Text);
            Assert.Null(StewardAskedBefore.Find(events, "Passport scan needed: upload it for the Payoneer identity check", Now)!.Value.Answer);
            Assert.Null(StewardAskedBefore.Find(events, "Confirm the delivery address of the printer paper order", Now));
            Assert.Null(StewardAskedBefore.Find(events, "Enter SMS code for Pinterest business login (phone number ending 41)", Now.AddDays(40)));
        }

        // ── what was read on the screen ──

        [Fact]
        public void WhatWasReadStaysInTheHistoryWithoutPasswordsCodesAndCards()
        {
            var guard = KliveAgentSecretGuard.WithKnown(new KnownSecret("Tr0ub4dor&3-long", "account-secret"));
            string page = "Welcome back, Anna. 1,240 followers. Your verification code is 482913. Card 4242 4242 4242 4242, CVC 123. " +
                "Password Tr0ub4dor&3-long. Vault hunter2. Order 20261230 shipped. Code: 731 904. PIN 5521. The price of the blue one is 1999 USD.";
            string kept = StewardReadHistory.For("computer_browser_inspect", page, guard, () => new[] { "hunter2" })!;
            foreach (string secret in new[] { "482913", "4242 4242", "CVC 123", "5521", "Tr0ub4dor", "hunter2", "731 904" }) Assert.DoesNotContain(secret, kept);
            foreach (string useful in new[] { "Anna", "1,240 followers", "1999 USD" }) Assert.Contains(useful, kept);
        }

        [Fact]
        public void LongPagesAreCut_ClipboardsAreNotKept_AndOtherToolsAreLeftAlone()
        {
            var guard = KliveAgentSecretGuard.WithKnown();
            string kept = StewardReadHistory.For("computer_read_screen", new string('a', 50_000), guard, () => Array.Empty<string>())!;
            Assert.InRange(kept.Length, StewardReadHistory.Kept, StewardReadHistory.Kept + 80);
            Assert.DoesNotContain("s3cret", StewardReadHistory.For("computer_clipboard_get", "s3cret", guard, () => Array.Empty<string>()));
            Assert.Null(StewardReadHistory.For("computer_click", "clicked", guard, () => Array.Empty<string>()));
            Assert.DoesNotContain("page", StewardReadHistory.For("computer_read_screen", "page text", guard, () => throw new IOException("vault"))!.Replace("page text", "page"));
        }
    }

    public class ContextLimitTests
    {
        [Fact]
        public void TheLimitIsAMillion_AlsoForSettingsSavedBefore_AndAChoiceMadeSinceStays()
        {
            Assert.Equal(1_000_000, new StewardSettings().WorkSliceTokenBudget);
            var old = Newtonsoft.Json.JsonConvert.DeserializeObject<StewardSettings>("{\"WorkSliceTokenBudget\":180000}")!;
            old.Normalize();
            Assert.Equal(1_000_000, old.WorkSliceTokenBudget);
            Assert.True(old.TrySet("workSliceTokenBudget", "180000"));
            old.Normalize();
            Assert.Equal(180_000, old.WorkSliceTokenBudget);

            var own = Newtonsoft.Json.JsonConvert.DeserializeObject<StewardSettings>("{\"WorkSliceTokenBudget\":120000}")!;
            own.Normalize();
            Assert.Equal(120_000, own.WorkSliceTokenBudget);
        }

        [Theory]
        [InlineData(260_000, 208_000)]   // a smaller model renews at 80% of what it holds
        [InlineData(2_000_000, 1_000_000)]
        public void AModelIsNeverGivenMoreThanItHolds(int window, int expected)
        {
            var policy = DemiurgeContextBudget.CreateContextWindowPolicy(new OpenRouterRouteContextLimits(window, 32_000, true, Array.Empty<OpenRouterModelContextLimit>()),
                8_192, new StewardSettings().WorkSliceTokenBudget) with { OpenRouter = false };
            Assert.Equal(expected, policy.WorkSliceTokenBudget);
            Assert.Null(policy.OnOpenRouter);
        }
    }
}
