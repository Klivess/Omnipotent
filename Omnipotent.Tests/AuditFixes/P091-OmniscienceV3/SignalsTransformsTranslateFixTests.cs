using System.Text.Json;
using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniscienceV3;
using Omnipotent.Services.OmniscienceV3.Api;
using Omnipotent.Services.OmniscienceV3.Kernel;
using Omnipotent.Services.OmniscienceV3.Kernel.Events;
using Omnipotent.Services.OmniscienceV3.Kernel.Jobs;
using Omnipotent.Services.OmniscienceV3.Kernel.Modules;
using Omnipotent.Services.OmniscienceV3.Kernel.Tactics;
using Omnipotent.Services.OmniscienceV3.Modules.Signalling;
using Omnipotent.Services.OmniscienceV3.Modules.Transforms;
using Omnipotent.Services.OmniscienceV3.Modules.Translate;
using Omnipotent.Services.OmniscienceV3.Storage;
using Omnipotent.Services.OmniscienceV3.Storage.Sqlite;
using Omnipotent.Tests.OmniscienceV3.WsC;

namespace Omnipotent.Tests.AuditFixes.P091_OmniscienceV3
{
    public class SignalsTransformsTranslateFixTests
    {
        private const string Self = SignalsHarness.Self, Ana = SignalsHarness.Ana, Ben = SignalsHarness.Ben, Cyd = SignalsHarness.Cyd, Bot = SignalsHarness.Bot;
        private const string General = SignalsHarness.General, Offtopic = SignalsHarness.Offtopic, Other = SignalsHarness.Other, Third = SignalsHarness.Third;
        private const long DayMs = 86_400_000L;

        private static async Task<TacticRunRecord> TacticAsync(SignalsHarness h, string key, object? parameters, params Selection[] selections)
        {
            string runId = await h.Runtime.Tactics.StartAsync(key, new TacticInput(selections, parameters == null ? null : JsonSerializer.SerializeToElement(parameters)), "tester");
            await h.Driver.RunUntilIdleAsync();
            return h.Runtime.Tactics.Get(runId)!;
        }

        private static async Task<List<TacticOutput>> OutputsAsync(SignalsHarness h, string key, object? parameters, params Selection[] selections)
        {
            var run = await TacticAsync(h, key, parameters, selections);
            Assert.True(run.State == TacticRunStates.Succeeded, run.Error);
            return JsonSerializer.Deserialize<List<TacticOutput>>(run.OutputsJson!, KernelJson.Options)!;
        }

        // ── I0268 ──

        [Fact]
        public async Task ARefusedWatchRule_IsCheckedAgain_AndActivates()
        {
            await using var h = await SignalsHarness.StartAsync();
            await h.SeedBackgroundVectorsAsync(300);
            var rule = await h.Signals.SaveWatchAsync(null, "Trips", new WatchDefinition("anyone planning a trip"), true, "tester", false, CancellationToken.None);
            await h.ScanAsync();
            Assert.Equal("active", Assert.Single(h.Signals.Watches()).State);
            // As a rule refused before the check was changed is stored.
            await h.Runtime.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "UPDATE sig_watch_state SET state='refused', reason='aimed at a special category', updated_at_ms=$n WHERE watch_id=$w",
                ("$n", h.Clock.NowMs), ("$w", rule.WatchId)));
            h.Clock.Advance(TimeSpan.FromMinutes(11));
            await h.ScanAsync();
            Assert.Equal("active", Assert.Single(h.Signals.Watches()).State);
        }

        // ── I0267 ──

        [Fact]
        public async Task AlertsOfAScanBatch_ArePublished_BeforeTheNextBatchIsScanned()
        {
            await using var h = await SignalsHarness.StartAsync();
            await h.Settings.SetAsync("signals.max_pushed_per_hour", 1000, "test");
            await h.PostAsync(General, Ana, "first", mention: Self);
            // More than one batch of ordinary messages behind it.
            for (int i = 0; i < 2_100; i++) await h.PostAsync(Other, Cyd, "chatter " + i);
            await h.PostAsync(Third, Ben, "last", mention: Self);
            // How far the scan had stored its alerts when each one was announced.
            var storedWhenAnnounced = new List<long>();
            using var sub = h.Runtime.Host.Events.Subscribe(e =>
            {
                if (e.Topic == Topics.Alert) storedWhenAnnounced.Add(h.Intel("SELECT COUNT(*) FROM sig_alerts"));
                return ValueTask.CompletedTask;
            });
            await h.ScanAsync();
            Assert.Equal(new long[] { 1, 2 }, storedWhenAnnounced);
        }

        // ── I0269 ──

        [Fact]
        public async Task TheHourlyCap_CountsAlertsAndNoticesTogether_UrgentOnesAside()
        {
            await using var h = await SignalsHarness.StartAsync();
            await h.Settings.SetAsync("signals.max_pushed_per_hour", 2, "test");
            Notice Make(string id, string severity) => new(id, "health", "test", h.Clock.NowMs, new { source = id }, severity, PersonTargeted: false);
            await h.Signals.NoticeAsync(Make("urgent", NoticeSeverity.Urgent), CancellationToken.None);
            await h.Signals.NoticeAsync(Make("one", NoticeSeverity.Attention), CancellationToken.None);
            await h.PostAsync(General, Ana, "first", mention: Self);
            await h.ScanAsync();
            Assert.Equal("pushed", Assert.Single(h.Alerts()).Delivery); // the urgent notice did not count
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            await h.PostAsync(Other, Ben, "second", mention: Self);
            await h.ScanAsync();
            Assert.Equal(new[] { "digest", "pushed" }, h.Alerts().Select(a => a.Delivery));
        }

        // ── I0270, I0271 ──

        [Fact]
        public async Task PhraseTracker_LimitsWhatIsInTheSelection_NotWhatIsEverywhere()
        {
            await using var h = await SignalsHarness.StartAsync(transforms: true);
            long now = h.Clock.NowMs;
            // 101+ older uses elsewhere, by a bot, and by someone whose analysis is off: none of them may use up the limit of 100.
            for (int i = 0; i < 120; i++) await h.PostAsync(General, Ana, "big yikes", sentAt: now - 90 * DayMs + i * 1000);
            for (int i = 0; i < 120; i++) await h.PostAsync(Other, Bot, "big yikes", sentAt: now - 80 * DayMs + i * 1000);
            for (int i = 0; i < 120; i++) await h.PostAsync(Other, Cyd, "big yikes", sentAt: now - 70 * DayMs + i * 1000);
            await h.Runtime.Stores.Operator.WriteAsync((c, tx) => AnalysisOff.Set(c, tx, new[] { "p-cyd" }, now));
            string first = await h.PostAsync(Other, Ben, "big yikes", sentAt: now - 60 * DayMs);
            await h.PostAsync(Other, Ben, "big yikes", sentAt: now - 59 * DayMs);
            await h.PostAsync(Other, Ana, "big yikes", sentAt: now - 58 * DayMs);

            var data = (await OutputsAsync(h, PhraseTrackerTactic.Key, new { phrase = "big yikes", maxMessages = 100 }, Selection.Of(SelectionKind.Guild, new[] { "discord:g2" })))[0].Data!.Value;
            Assert.Equal((3, 2), (data.GetProperty("uses").GetInt32(), data.GetProperty("people").GetInt32()));
            Assert.Equal(first, data.GetProperty("first").GetProperty("messageId").GetString());
            Assert.False(data.GetProperty("truncated").GetBoolean());
            Assert.Equal(new[] { ("p-ben", 2), ("p-ana", 1) }, data.GetProperty("adopters").EnumerateArray().Select(a => (a.GetProperty("personId").GetString()!, a.GetProperty("uses").GetInt32())));
            var pickup = Assert.Single(data.GetProperty("pickups").EnumerateArray());
            Assert.Equal(("p-ben", "p-ana", DayMs), (pickup.GetProperty("from").GetString(), pickup.GetProperty("to").GetString(), pickup.GetProperty("gapMs").GetInt64()));

            // By conversation likewise, and the limit still reports itself when the selection really holds more.
            var conversation = (await OutputsAsync(h, PhraseTrackerTactic.Key, new { phrase = "big yikes", maxMessages = 100 }, Selection.Of(SelectionKind.Conversation, new[] { Other })))[0].Data!.Value;
            Assert.Equal(3, conversation.GetProperty("uses").GetInt32());
            var full = (await OutputsAsync(h, PhraseTrackerTactic.Key, new { phrase = "big yikes", maxMessages = 100 }, Selection.Of(SelectionKind.Guild, new[] { "discord:g1" })))[0].Data!.Value;
            Assert.True(full.GetProperty("truncated").GetBoolean());
        }

        // ── I0272 ──

        [Fact]
        public async Task ACustomChart_NeverReplacesASavedViewOfAnotherPage()
        {
            await using var h = await SignalsHarness.StartAsync(transforms: true);
            await h.Runtime.Stores.Operator.WriteAsync((c, tx) => c.Exec(tx,
                "INSERT INTO saved_views(view_id, page, name, state_json, created_at_ms, updated_at_ms) VALUES('old','explore','My query','{\"q\":1}',1,1)"));
            var dataset = new Selection(SelectionKind.Dataset, new[] { new SelectionItem(SignalsModule.AlertsDataset) });
            var refused = await TacticAsync(h, CustomChartTactic.Key, new { name = "Chart", measures = new[] { "count" }, viewId = "old" }, dataset);
            Assert.Equal(TacticRunStates.Failed, refused.State);
            Assert.Contains("not a dashboard chart", refused.Error);
            using (var op = h.Runtime.Stores.Operator.OpenRead())
            {
                Assert.Equal("explore|My query|{\"q\":1}", op.Scalar<string>(null, "SELECT page || '|' || name || '|' || state_json FROM saved_views WHERE view_id='old'"));
                Assert.Equal(0L, op.Scalar<long>(null, "SELECT COUNT(*) FROM audit_log WHERE action='chart.save'"));
            }
            // A chart is still replaced by its id.
            string viewId = (await OutputsAsync(h, CustomChartTactic.Key, new { name = "One", measures = new[] { "count" } }, dataset))[0].Data!.Value.GetProperty("viewId").GetString()!;
            await OutputsAsync(h, CustomChartTactic.Key, new { name = "Two", measures = new[] { "count" }, viewId }, dataset);
            using var after = h.Runtime.Stores.Operator.OpenRead();
            Assert.Equal("Two", after.Scalar<string>(null, "SELECT name FROM saved_views WHERE view_id=$v", ("$v", viewId)));
        }

        // ── I0273, I0274, I0275 ──

        private static BundleItemDto Item(string id, string kind = "message") => new(kind, id, null);

        [Fact]
        public async Task ManyAddingToOneBundleAtOnce_KeepAllTheirItems()
        {
            await using var h = await SignalsHarness.StartAsync(transforms: true);
            var bundle = await h.Transforms!.SaveBundleAsync(null, "Case", null, new[] { Item("start") }, "Ann (1)", default);
            await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => h.Transforms.SaveBundleAsync(bundle.BundleId, "Case", null, new[] { Item("m" + i) }, "Ann (1)", default))));
            Assert.Equal(41, h.Transforms.Bundle(bundle.BundleId)!.Items.Count);
        }

        [Fact]
        public async Task ABundle_IsChangedOnlyByItsMaker_Klives_OrKliveAgent_AlsoThroughAPlaybook()
        {
            await using var h = await SignalsHarness.StartAsync();
            var transforms = new TransformsModule(null, () => "1");
            await using var runtime = await V3Runtime.StartAsync(new V3RuntimeOptions
            {
                Paths = new StorePaths(Path.Combine(Path.GetTempPath(), "omniv3_p091_" + Guid.NewGuid().ToString("N"))), Clock = h.Clock, LlmClient = h.Llm, Log = _ => { }, LogError = (_, _) => { },
                Kernel = new KernelOptions { StartWorkers = false, StartLoop = false }, Modules = new IIntelModule[] { transforms },
            });
            async Task<bool> MayAsync(string id, string actor)
            {
                try { await transforms.SaveBundleAsync(id, "Case", null, new[] { Item(Guid.NewGuid().ToString("N")) }, actor, default); return true; }
                catch (TacticRefusedException) { return false; }
            }
            Task PlaybookAsync(string id, string by, long atMs = 1) => runtime.Stores.Operator.WriteAsync((c, tx) =>
                c.Exec(tx, "INSERT INTO audit_log(at_ms, actor, action, target, detail_json) VALUES($n,$a,'playbook.save',$t,'{}')", ("$n", atMs), ("$a", by), ("$t", id)));
            await PlaybookAsync("pb_owner", "Klives (1)");
            await PlaybookAsync("pb_mallory", "Mallory (3)");
            await PlaybookAsync("x (1)", "Mallory (3)"); // an id made to look like Klives

            string id = (await transforms.SaveBundleAsync(null, "Case", null, new[] { Item("a") }, "Ann (2)", default)).BundleId;
            foreach (string allowed in new[] { "Ann (2)", "Ann Renamed (2)", "Klives (1)", "kliveagent", "playbook:pb_owner" }) Assert.True(await MayAsync(id, allowed), allowed);
            foreach (string denied in new[] { "Mallory (3)", "Klives (1) (3)", "unknown", "playbook:pb_mallory", "playbook:x (1)", "playbook:never (1)" })
            {
                Assert.False(await MayAsync(id, denied), denied);
                Assert.Equal(ApiErrors.Forbidden, (await Assert.ThrowsAsync<ApiException>(() => transforms.DeleteBundleAsync(id, denied, default))).Code);
            }
            Assert.NotNull(transforms.Bundle(id));
            // What a playbook made belongs to whoever saved the playbook.
            string made = (await transforms.SaveBundleAsync(null, "Weekly", null, new[] { Item("a") }, "playbook:pb_mallory", default)).BundleId;
            Assert.True(await MayAsync(made, "Mallory (3)"));
            Assert.False(await MayAsync(made, "Ann (2)"));
            Assert.True(await transforms.DeleteBundleAsync(id, "Ann (2)", default));
            Assert.False(await transforms.DeleteBundleAsync(id, "Mallory (3)", default));

            // Saving over someone's playbook afterwards does not hand over what it made, also where only the time is left to tell.
            string weekly = (await transforms.SaveBundleAsync(null, "Weekly", null, new[] { Item("a") }, "playbook:pb_owner", default)).BundleId;
            h.Clock.Advance(TimeSpan.FromMinutes(1));
            await PlaybookAsync("pb_owner", "Mallory (3)", h.Clock.NowMs);
            for (int round = 0; round < 2; round++)
            {
                foreach (string denied in new[] { "Mallory (3)", "playbook:pb_owner", "playbook:pb_mallory" })
                {
                    Assert.False(await MayAsync(weekly, denied), denied);
                    Assert.Equal(ApiErrors.Forbidden, (await Assert.ThrowsAsync<ApiException>(() => transforms.DeleteBundleAsync(weekly, denied, default))).Code);
                }
                Assert.True(await MayAsync(weekly, "Klives (1)"));
                await runtime.Stores.Operator.WriteAsync((c, tx) => c.Exec(tx, "DELETE FROM audit_log WHERE action='bundle.create' AND target=$b", ("$b", weekly)));
            }
        }

        [Fact]
        public async Task AddingWithoutATitle_KeepsTheTitleTheBundleHasWhenItIsWritten()
        {
            await using var h = await SignalsHarness.StartAsync(transforms: true);
            string m = await h.PostAsync(General, Ana, "hello"), n = await h.PostAsync(General, Ana, "again");
            string id = (await h.Transforms!.SaveBundleAsync(null, "Old", null, new[] { Item(m) }, "tester", default)).BundleId;
            await h.Transforms.SaveBundleAsync(id, "New", null, Array.Empty<BundleItemDto>(), "tester", default);
            await OutputsAsync(h, EvidenceBundleTactic.Key, new { bundleId = id }, Selection.Of(SelectionKind.Message, new[] { n }, "test"));
            Assert.Equal(("New", 2), (h.Transforms.Bundle(id)!.Title, h.Transforms.Bundle(id)!.Items.Count));
            // A rename between the start of a titleless add and its write stands: the title is read in the write itself.
            await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => h.Transforms.SaveBundleAsync(id, i == 20 ? "Newest" : null, null, new[] { Item("m" + i) }, "tester", default))));
            Assert.Equal(("Newest", 42), (h.Transforms.Bundle(id)!.Title, h.Transforms.Bundle(id)!.Items.Count));
            foreach (string? none in new[] { null, " ", new string('x', 161) })
                await Assert.ThrowsAsync<ArgumentException>(() => h.Transforms.SaveBundleAsync(null, none, null, new[] { Item(m) }, "tester", default));
            await Assert.ThrowsAsync<KeyNotFoundException>(() => h.Transforms.SaveBundleAsync("bnone", null, null, new[] { Item(m) }, "tester", default));
        }

        [Fact]
        public async Task ABundleExport_WithholdsMessageText_FromACallerWhoMayNotReadIt()
        {
            await using var h = await SignalsHarness.StartAsync(transforms: true);
            string m = await h.PostAsync(General, Ana, "the secret plan");
            string id = (await h.Transforms!.SaveBundleAsync(null, "Case", null, new[] { Item(m) }, "tester", default)).BundleId;
            foreach (string format in new[] { "markdown", "json" })
            {
                Assert.Contains("the secret plan", h.Transforms.ExportBundle(id, format));
                string withheld = h.Transforms.ExportBundle(id, format, messageText: false);
                Assert.DoesNotContain("secret", withheld);
                Assert.Contains("ithheld", withheld);
            }
        }

        // ── I0276, I0277 ──

        private static LlmResult Fail(LlmErrorKind kind) => new(false, null, null, kind, kind.ToString(), null, "fake-model", "fake", 0, 0, 0, 0, 5);

        private static bool Translating(LlmRequest r, string text) => r.Purpose == "translate.batch" && r.Turns[^1].Content.Contains(text, StringComparison.Ordinal);

        private static int Calls(SignalsHarness h) { lock (h.Llm.Requests) return h.Llm.Requests.Count(r => r.Purpose == "translate.batch"); }

        [Fact]
        public async Task ARefusedMessage_CostsItsNeighboursNothing_AndReadsAsFailed()
        {
            await using var h = await SignalsHarness.StartAsync(classification: true, translate: true, transforms: true);
            var ids = new List<string>();
            for (int i = 0; i < 6; i++) ids.Add(await h.PostAsync(General, Ana, i == 3 ? "BADWORD привет как дела" : "привет как дела"));
            h.Llm.Override = r => Translating(r, "BADWORD") ? Fail(LlmErrorKind.Refused) : null;
            var result = await h.Translate!.TranslateAsync(ids, null, default);
            Assert.Equal(new[] { "translated", "translated", "translated", "failed", "translated", "translated" }, result.Items.Select(i => i.State));
            Assert.Contains("refused", result.Items[3].Note);

            // An answer that is not JSON at all, and one the model cut off.
            foreach (var bad in new[] { FakeLlm.Ok("{\"items\":[", ""), Fail(LlmErrorKind.Truncated), Fail(LlmErrorKind.NoStructuredOutput) })
            {
                string good = await h.PostAsync(General, Ben, "привет как дела"), broken = await h.PostAsync(General, Ben, "BADWORD привет");
                h.Llm.Override = r => Translating(r, "BADWORD") ? bad : null;
                var again = await h.Translate.TranslateAsync(new[] { broken, good }, null, default);
                Assert.Equal(new[] { "failed", "translated" }, again.Items.Select(i => i.State));
            }
        }

        [Fact]
        public async Task TheBackgroundQueue_KeepsMovingPastARefusedMessage_AndKeepsWhatWasDoneBeforeAnOutage()
        {
            await using var h = await SignalsHarness.StartAsync(classification: true, translate: true);
            await h.Settings.SetAsync("translate.batch", 2, "test");
            await h.Driver.RunUntilIdleAsync(); // the schedules start counting here
            async Task QueueAsync(params string[] messages) => await h.Runtime.Stores.Intel.WriteAsync((c, tx) =>
            {
                for (int i = 0; i < messages.Length; i++)
                    c.Exec(tx, "INSERT INTO tr_queue(message_id, version, lang, priority, sent_at_ms) VALUES($m,1,'ru',$p,$t)", ("$m", messages[i]), ("$p", messages.Length - i), ("$t", h.Clock.NowMs));
            });
            string bad = await h.PostAsync(General, Ana, "BADWORD привет как дела"), a = await h.PostAsync(General, Ana, "привет как дела"), b = await h.PostAsync(General, Ben, "привет как дела");
            await QueueAsync(bad, a, b);
            h.Llm.Override = r => Translating(r, "BADWORD") ? Fail(LlmErrorKind.Refused) : null;
            h.Clock.Advance(TimeSpan.FromMinutes(11));
            await h.Driver.RunUntilIdleAsync();
            h.Driver.AssertNoFailures();
            Assert.Equal(0, h.Intel("SELECT COUNT(*) FROM tr_queue"));
            Assert.Equal(new[] { a, b }.OrderBy(x => x), h.Translate!.Cached(new[] { bad, a, b }).Keys.OrderBy(x => x));

            // The model goes away after the first of two: that one is kept and off the queue, the other waits with no attempt
            // counted against it, both calls' messages are counted, and the job says it was cut off.
            string c1 = await h.PostAsync(General, Ana, "привет как дела"), c2 = await h.PostAsync(General, Ben, "LATER привет");
            await QueueAsync(c1, c2);
            h.Llm.Override = r => !Translating(r, "LATER") ? null : Fail(Translating(r, "как дела") ? LlmErrorKind.Refused : LlmErrorKind.RateLimited);
            h.Clock.Advance(TimeSpan.FromMinutes(61));
            await h.Driver.RunUntilIdleAsync();
            Assert.Contains(h.Driver.Ran, r => r.Kind == TranslateModule.AutoKind && r.State != "succeeded");
            Assert.Equal((1L, 1L), (h.Intel("SELECT COUNT(*) FROM tr_queue"), h.Intel("SELECT COUNT(*) FROM tr_queue WHERE message_id=$m AND attempts=0", ("$m", c2))));
            Assert.Equal(c1, Assert.Single(h.Translate.Cached(new[] { c1, c2 })).Key);
            Assert.Equal(3, h.Translate.Status().UsedThisHour);

            // Asked for in the meantime: taken off the queue without a second call.
            h.Llm.Override = null;
            await h.Translate.TranslateAsync(new[] { c2 }, null, default);
            int calls = Calls(h);
            h.Clock.Advance(TimeSpan.FromHours(2));
            await h.Driver.RunUntilIdleAsync();
            Assert.Equal((0L, calls), (h.Intel("SELECT COUNT(*) FROM tr_queue"), Calls(h)));
        }

        [Theory]
        [InlineData("[]")]
        [InlineData("null")]
        [InlineData("\"no\"")]
        [InlineData("{}")]
        [InlineData("{\"items\":{}}")]
        [InlineData("{\"items\":[]}")]
        [InlineData("{\"items\":[\"x\",null,[1]]}")]
        [InlineData("{\"items\":[{\"ref\":true,\"text\":\"x\"},{\"ref\":{},\"text\":\"x\"},{\"text\":\"x\"}]}")]
        [InlineData("{\"items\":[{\"ref\":\"1\",\"text\":\"\\ud83d\"}]}")]
        public async Task AnAnswerInAnotherForm_CostsTheNeighboursNothing_AndIsPaidForOnce(string answer)
        {
            await using var h = await SignalsHarness.StartAsync(classification: true, translate: true);
            await h.Driver.RunUntilIdleAsync(); // the schedules start counting here
            string bad = await h.PostAsync(General, Ana, "BADWORD привет как дела"), a = await h.PostAsync(General, Ana, "привет как дела"), b = await h.PostAsync(General, Ben, "привет как дела");
            await h.Runtime.Stores.Intel.WriteAsync((c, tx) =>
            {
                foreach (string m in new[] { bad, a, b })
                    c.Exec(tx, "INSERT INTO tr_queue(message_id, version, lang, priority, sent_at_ms) VALUES($m,1,'ru',1,$t)", ("$m", m), ("$t", h.Clock.NowMs));
            });
            int sent = 0;
            h.Llm.Override = r =>
            {
                if (r.Purpose == "translate.batch") sent += r.Turns[^1].Content.Split("<m ref=").Length - 1;
                return Translating(r, "BADWORD") ? FakeLlm.Ok(answer, "") : null;
            };
            h.Clock.Advance(TimeSpan.FromMinutes(11));
            await h.Driver.RunUntilIdleAsync();
            h.Driver.AssertNoFailures();
            Assert.Equal(0, h.Intel("SELECT COUNT(*) FROM tr_queue"));
            Assert.Equal(new[] { a, b }.OrderBy(x => x), h.Translate!.Cached(new[] { bad, a, b }).Keys.OrderBy(x => x));
            Assert.Equal(sent, h.Translate.Status().UsedThisHour);
            Assert.InRange(sent, 8, 10); // three, halved down to the bad one, which is asked twice more alone
        }

        [Fact]
        public async Task ALongMessage_IsSentWhole_AndAngleBracketsComeBack()
        {
            await using var h = await SignalsHarness.StartAsync(classification: true, translate: true);
            string text = "привет <3 " + string.Join(' ', Enumerable.Range(0, 600).Select(i => "w" + i));
            Assert.InRange(text.Length, 2_100, 4_000);
            string id = await h.PostAsync(General, Ana, text), huge = await h.PostAsync(General, Ana, "привет " + new string('x', 9_000));
            // A model that returns what it was given.
            h.Llm.Override = r =>
            {
                if (r.Purpose != "translate.batch") return null;
                string user = r.Turns[^1].Content;
                var items = System.Text.RegularExpressions.Regex.Matches(user, "<m ref=\"([0-9]+)\"[^>]*>(.*?)</m>", System.Text.RegularExpressions.RegexOptions.Singleline)
                    .Select(m => new { @ref = m.Groups[1].Value, lang = "ru", text = m.Groups[2].Value });
                return FakeLlm.Ok(JsonSerializer.Serialize(new { items }), user);
            };
            var result = await h.Translate!.TranslateAsync(new[] { id, huge }, null, default);
            Assert.Equal((text, false), (result.Items[0].Translation, result.Items[0].Lossy));
            Assert.True(result.Items[1].Lossy); // cut: said so

            // A translation of the first version of the prompt, which cut long messages silently, is made again.
            await h.Runtime.Stores.Intel.WriteAsync((c, tx) => c.Exec(tx, "UPDATE tr_messages SET prompt_version='translate-1', text='cut' WHERE message_id=$m", ("$m", id)));
            Assert.Empty(h.Translate.Cached(new[] { id }));
            Assert.Equal(text, (await h.Translate.TranslateAsync(new[] { id }, null, default)).Items[0].Translation);
        }
    }
}
