using Omnipotent.Services.KliveLLM;

namespace Omnipotent.Tests.AuditFixes.P071KliveLLM
{
    /// <summary>Spending rules when a primary is replaced, budgets at two levels, and the routing history.</summary>
    public class LlmRoutingAuditTests
    {
        private static readonly DateTime Now = new(2026, 11, 11, 12, 0, 0, DateTimeKind.Utc);
        private static readonly LlmCaller Captions = LlmConsumerCatalog.Callers.OmniTumblrCaptions;

        private static LlmRouterDefinition Added(string id, LlmBilling billing, bool enabled = true) => new()
        {
            Id = id, Name = id.ToUpperInvariant(), BaseUrl = $"https://{id}.test/v1", DefaultModel = id + "-model", Billing = billing, Enabled = enabled,
        };

        private static LlmRouteDecision Resolve(LlmRoutingDocument doc, LlmCaller caller, Func<string, LlmUsageSnapshot?>? usage = null)
        {
            doc.Normalize();
            return LlmRouteResolver.Resolve(doc, LlmRouterRegistry.Merge(doc.Routers), LlmRouterIds.AIRouter, caller, false, Now, usage);
        }

        private static List<LlmFallbackTarget> To(params string[] routers) => routers.Select(r => new LlmFallbackTarget { Router = r }).ToList();

        private static LlmRoutingDocument Routed(string router, LlmBilling billing, bool enabled, params string[] fallbacks)
        {
            var doc = new LlmRoutingDocument();
            doc.Routers.Add(Added("paid", LlmBilling.PerToken));
            doc.Routers.Add(Added("flat2", LlmBilling.Flat));
            doc.Routers.Add(Added(router, billing, enabled));
            doc.Services["OmniTumblr"] = new LlmRoutePolicy { Router = router, Fallbacks = To(fallbacks) };
            return doc;
        }

        [Fact]
        public void PrimaryOnly_ASwitchedOffFlatRouter_IsNotReplacedByAPaidOne()
        {
            var blocked = Resolve(Routed("flat", LlmBilling.Flat, false, "paid"), Captions);
            Assert.Equal(RemoteLLMFailureKind.SpendingNotAllowed, blocked.Block);
            Assert.Contains("switched off", blocked.BlockReason);
            Assert.Contains("PAID", blocked.BlockReason);

            var moved = Resolve(Routed("flat", LlmBilling.Flat, false, "paid", "flat2"), Captions);
            Assert.False(moved.IsBlocked);
            Assert.Equal("flat2", moved.Primary!.Id);
            Assert.Empty(moved.Fallbacks);
        }

        [Fact]
        public void PrimaryOnly_APaidRouterMayStillBeReplacedByAPaidOne_AndAnywhereByAny()
        {
            Assert.Equal("paid", Resolve(Routed("paid2", LlmBilling.PerToken, false, "paid"), Captions).Primary!.Id);

            var anywhere = Routed("flat", LlmBilling.Flat, false, "paid");
            anywhere.Services["OmniTumblr"].Spending = LlmSpending.Anywhere;
            Assert.Equal("paid", Resolve(anywhere, Captions).Primary!.Id);
        }

        [Fact]
        public void PrimaryOnly_AMissingOrLocalPrimary_IsNotReplacedByAPaidOne()
        {
            var missing = Routed("flat", LlmBilling.Flat, true, "paid");
            missing.Services["OmniTumblr"].Router = "gone";
            Assert.Equal(RemoteLLMFailureKind.SpendingNotAllowed, Resolve(missing, Captions).Block);

            var local = Routed("flat", LlmBilling.Flat, true);
            local.Services["Demiurge"] = new LlmRoutePolicy { Router = LlmRouterIds.Local, Fallbacks = To("paid") };
            Assert.Equal(RemoteLLMFailureKind.SpendingNotAllowed, Resolve(local, LlmConsumerCatalog.Callers.DemiurgeCommander).Block);
            local.Services["Demiurge"].Fallbacks = To("paid", "flat2");
            Assert.Equal("flat2", Resolve(local, LlmConsumerCatalog.Callers.DemiurgeCommander).Primary!.Id);
        }

        private static LlmRoutingDocument TwoBudgets(string laneAction, double laneUsd, string serviceAction, double serviceUsd)
        {
            var doc = Routed("paid2", LlmBilling.PerToken, true, "flat2");
            doc.Services["OmniTumblr"].Budget = new LlmBudget { DailyUsd = serviceUsd, Action = serviceAction };
            doc.Lanes["OmniTumblr/captions"] = new LlmRoutePolicy { Budget = new LlmBudget { DailyUsd = laneUsd, Action = laneAction } };
            return doc;
        }

        [Fact]
        public void ALaneBudget_DoesNotHideTheServicesBlock()
        {
            LlmUsageSnapshot? Spent(string key) => new(60, 60, 0, 0);
            var d = Resolve(TwoBudgets("warn", 200, "block", 50), Captions, Spent);
            Assert.Equal(RemoteLLMFailureKind.BudgetExceeded, d.Block);
            Assert.Equal("service", d.BudgetScope);
            Assert.Equal(TimeSpan.FromHours(12), d.BlockRetryAfter);

            // And the other way round, with both over their line.
            var lane = Resolve(TwoBudgets("block", 20, "warn", 50), Captions, Spent);
            Assert.Equal(RemoteLLMFailureKind.BudgetExceeded, lane.Block);
            Assert.Equal("lane", lane.BudgetScope);
            Assert.Contains(lane.Warnings, w => w.StartsWith("OmniTumblr has reached"));

            var fallback = Resolve(TwoBudgets("warn", 20, "fallback", 50), Captions, Spent);
            Assert.False(fallback.IsBlocked);
            Assert.Equal("flat2", fallback.Primary!.Id);
            Assert.Contains(fallback.Warnings, w => w.Contains("Captions has reached"));

            // Nothing reached: the lane's own budget is the one shown, as before.
            var calm = Resolve(TwoBudgets("warn", 200, "block", 500), Captions, _ => new LlmUsageSnapshot(1, 1, 0, 0));
            Assert.Equal("lane", calm.BudgetScope);
            Assert.False(calm.IsBlocked);
        }

        [Fact]
        public void ABudgetCountingUnpricedTokens_SaysSo()
        {
            var d = Resolve(TwoBudgets("warn", 200, "block", 500), Captions, _ => new LlmUsageSnapshot(3, 3, 1_000_000, 1_000_000, 1_000_000, 1_000_000, 3, 3));
            Assert.Contains(d.Warnings, w => w.Contains("no price") && w.Contains("$3.00"));
            Assert.Null(LlmBudgets.UnpricedNote(new LlmBudget { DailyTokens = 5 }, new LlmUsageSnapshot(3, 3, 1, 1, 1, 1, 3, 3)));
        }

        [Fact]
        public void PricesOfAnthropicsOwnModelNames_ComeFromOpenRoutersCatalogue()
        {
            var book = LlmPriceBook.InMemory();
            book.ImportOpenRouterCatalogue(Newtonsoft.Json.Linq.JArray.Parse(
                "[{\"id\":\"anthropic/claude-sonnet-4.5\",\"pricing\":{\"prompt\":\"0.000003\",\"completion\":\"0.000015\"}}," +
                "{\"id\":\"anthropic/claude-3.5-haiku\",\"pricing\":{\"prompt\":\"0.0000008\",\"completion\":\"0.000004\"}}," +
                "{\"id\":\"anthropic/claude-opus-4\",\"pricing\":{\"prompt\":\"0.000015\",\"completion\":\"0.000075\"}}]"));
            Assert.Equal(3, book.Find("anthropic-direct", "claude-sonnet-4-5-20250929")!.InputPerMTok!.Value, 6);
            Assert.Equal(3, book.Find("anthropic-direct", "claude-sonnet-4-5")!.InputPerMTok!.Value, 6);
            Assert.Equal(0.8, book.Find("anthropic-direct", "claude-3-5-haiku-20241022")!.InputPerMTok!.Value, 6);
            Assert.Equal(15, book.Find("anthropic-direct", "claude-opus-4-20250514")!.InputPerMTok!.Value, 6);
            Assert.Null(book.Find("anthropic-direct", "claude-opus-4-5"));
        }

        private static async Task InStore(Func<string, Task> test)
        {
            string dir = Path.Combine(Path.GetTempPath(), "klivellm-audit-" + Guid.NewGuid().ToString("N"));
            try { await test(dir); }
            finally { try { Directory.Delete(dir, true); } catch { } }
        }

        private static bool Route(LlmRoutingStore store, string router, string note)
            => store.Mutate(doc => { doc.Services["Stratum"] = new LlmRoutePolicy { Router = router }; return null; }, "Klives", note).Ok;

        [Fact]
        public Task AHistoryThatCannotBeWritten_DoesNotFailASavedChange_AndIsWrittenWithTheNext() => InStore(dir =>
        {
            string history = Path.Combine(dir, "routing-history.jsonl");
            var store = LlmRoutingStore.Load(dir, null);
            Assert.True(Route(store, LlmRouterIds.OpenRouter, "one"));
            using (new FileStream(history, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.True(Route(store, LlmRouterIds.AIRouter, "two"));
                Assert.Equal(LlmRouterIds.AIRouter, store.Current.Services["Stratum"].Router);
                Assert.Equal(new long[] { 2, 1 }, store.History().Select(h => h.Revision));
                Assert.Equal(LlmRouterIds.AIRouter, store.HistoryEntry(2)!.After!.Services["Stratum"].Router);
            }
            // What the page was told is what a restart loads.
            Assert.Equal(2, LlmRoutingStore.Load(dir, null).Revision);

            Assert.True(Route(store, LlmRouterIds.OpenAI, "three"));
            var reopened = LlmRoutingStore.Load(dir, null);
            Assert.Equal(new[] { "three", "two", "one" }, reopened.History().Select(h => h.Note));
            Assert.Equal(LlmRouterIds.AIRouter, reopened.HistoryEntry(2)!.After!.Services["Stratum"].Router);
            return Task.CompletedTask;
        });

        [Fact]
        public Task ADocumentThatCannotBeWritten_ChangesNothing() => InStore(dir =>
        {
            var store = LlmRoutingStore.Load(dir, null);
            Assert.True(Route(store, LlmRouterIds.OpenRouter, "one"));
            using (new FileStream(Path.Combine(dir, "routing.json"), FileMode.Open, FileAccess.Read, FileShare.Read))
                Assert.False(Route(store, LlmRouterIds.AIRouter, "two"));
            Assert.Equal(1, store.Revision);
            Assert.Equal(new long[] { 1 }, store.History().Select(h => h.Revision));
            Assert.Equal(LlmRouterIds.OpenRouter, LlmRoutingStore.Load(dir, null).Current.Services["Stratum"].Router);
            return Task.CompletedTask;
        });

        [Fact]
        public Task TheHistoryList_IsServedWithoutReadingTheFileAgain_AndCarriesNoDocuments() => InStore(dir =>
        {
            var store = LlmRoutingStore.Load(dir, null);
            Assert.True(Route(store, LlmRouterIds.OpenRouter, "one"));
            Assert.Single(store.History());
            Assert.True(Route(store, LlmRouterIds.AIRouter, "two"));
            using (new FileStream(Path.Combine(dir, "routing-history.jsonl"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var list = store.History();
                Assert.Equal(new[] { "two", "one" }, list.Select(h => h.Note));
                Assert.All(list, h => Assert.True(h.Before == null && h.After == null && h.Changes.Count > 0));
            }
            Assert.All(store.History(10, includeDocuments: true), h => Assert.NotNull(h.After));
            Assert.Null(store.HistoryEntry(9));
            return Task.CompletedTask;
        });
    }
}
