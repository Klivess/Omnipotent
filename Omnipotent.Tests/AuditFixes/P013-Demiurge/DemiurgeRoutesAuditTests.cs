using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using Omnipotent.Data_Handling;
using Omnipotent.Profiles.Permissions;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Discord;
using ApiService = Omnipotent.Services.KliveAPI.KliveAPI;

namespace Omnipotent.Tests.AuditFixes.P013Demiurge
{
    /// <summary>
    /// Pins the P013 fixes in DemiurgeRoutes and the Discord surface: the public webhook's Steward ID
    /// check, delivery IDs that only count once ingested, a streamed history export, lifecycle
    /// preconditions and serialisation, Klives-only approval buttons and persisted report marks.
    /// </summary>
    public class DemiurgeRoutesAuditTests
    {
        [Theory]
        [InlineData("0f8fceb2a5b94d3c9a0f6b2b6d1f3a77", true)]
        [InlineData("legacy-project_01", true)]
        [InlineData(@"\\evil.example\s\x", false)]
        [InlineData(@"C:\Windows\Temp\x", false)]
        [InlineData("../other", false)]
        [InlineData("./0f8fceb2a5b94d3c9a0f6b2b6d1f3a77", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void WebhookStewardID_MustBeAPlainFileName(string? id, bool plain)
            => Assert.Equal(plain, DemiurgeRoutes.IsPlainStewardID(id));

        [Fact]
        public void FailedDelivery_StaysRetryable_SucceededOne_IsADuplicate()
        {
            var routes = new DemiurgeRoutes(null!);
            const string key = "s/h/delivery-1";

            Assert.Equal(DemiurgeRoutes.DeliveryClaim.New, routes.ClaimDelivery(key));
            // A retry while the first attempt is still ingesting is told to come back, not "duplicate".
            Assert.Equal(DemiurgeRoutes.DeliveryClaim.InFlight, routes.ClaimDelivery(key));

            routes.CompleteDelivery(key, succeeded: false);
            Assert.Equal(DemiurgeRoutes.DeliveryClaim.New, routes.ClaimDelivery(key));

            routes.CompleteDelivery(key, succeeded: true);
            Assert.Equal(DemiurgeRoutes.DeliveryClaim.Duplicate, routes.ClaimDelivery(key));
        }

        [Fact]
        public void DeliveryIds_StayBounded()
        {
            var routes = new DemiurgeRoutes(null!);
            for (int i = 0; i < 12_000; i++)
            {
                string key = "s/h/" + i;
                Assert.Equal(DemiurgeRoutes.DeliveryClaim.New, routes.ClaimDelivery(key));
                routes.CompleteDelivery(key, succeeded: true);
            }
            Assert.True(routes.DeliveryIdCount <= 5000, $"{routes.DeliveryIdCount} delivery IDs kept");
            // The newest are the ones kept.
            Assert.Equal(DemiurgeRoutes.DeliveryClaim.Duplicate, routes.ClaimDelivery("s/h/11999"));
        }

        [Fact]
        public async Task HistoryExport_StreamsBomHeaderAndQuotedRows()
        {
            var events = new[]
            {
                new StewardEvent { Sequence = 1, EventID = "e1", Type = "status", Author = "klives", Text = "héllo, \"quoted\"" },
                new StewardEvent { Sequence = 2, EventID = "e2", Type = "tool", Author = "commander", Text = "plain" },
            };
            using var output = new MemoryStream();
            long count = await DemiurgeRoutes.WriteEventsCsvAsync(output, events);

            Assert.Equal(2, count);
            byte[] bytes = output.ToArray();
            Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes.Take(3).ToArray());
            string[] lines = Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3).Split("\r\n");
            Assert.StartsWith("sequence,eventID,timestampUtc,type", lines[0]);
            Assert.StartsWith("1,e1,", lines[1]);
            Assert.Contains("\"héllo, \"\"quoted\"\"\"", lines[1]);
            Assert.StartsWith("2,e2,", lines[2]);
            Assert.Equal("", lines[3]);
        }

        [Fact]
        public async Task HistoryExport_DoesNotEnumerateAheadOfTheStream()
        {
            int produced = 0;
            IEnumerable<StewardEvent> Lazy()
            {
                for (int i = 0; i < 3; i++)
                {
                    produced++;
                    yield return new StewardEvent { Sequence = i, Text = new string('x', 10) };
                }
            }
            using var output = new MemoryStream();
            Assert.Equal(3, await DemiurgeRoutes.WriteEventsCsvAsync(output, Lazy()));
            Assert.Equal(3, produced);
        }

        [Fact]
        public async Task HistoryExport_LogThatFailsPartway_BreaksTheDownloadAndIsLogged()
        {
            // More than the writer's 64 KB buffer, so rows are already on the wire when the read fails.
            static IEnumerable<StewardEvent> Failing()
            {
                for (int i = 0; i < 200; i++) yield return new StewardEvent { Sequence = i, Text = new string('x', 1000) };
                throw new IOException("disk read failed");
            }
            var logged = new ConcurrentQueue<Exception>();
            bool? disconnected = null;
            await Assert.ThrowsAnyAsync<Exception>(async () =>
            {
                using var response = await ExportAsync(Failing(), logged, d => disconnected = d);
                await response.Content.ReadAsByteArrayAsync();
            });
            Assert.Equal("disk read failed", Assert.Single(logged).Message);
            Assert.False(disconnected);
        }

        [Fact]
        public async Task HistoryExport_LogThatCannotBeOpened_AnswersAnError()
        {
            static IEnumerable<StewardEvent> Locked()
            {
                if (DateTime.UtcNow.Year > 1) throw new IOException("in use by another process");
                yield break;
            }
            var logged = new ConcurrentQueue<Exception>();
            using var response = await ExportAsync(Locked(), logged, _ => { });
            Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
            Assert.Empty(logged);
        }

        [Theory]
        [InlineData(0)]
        [InlineData(300)]
        public async Task HistoryExport_WholeLog_ArrivesComplete(int rows)
        {
            var events = Enumerable.Range(0, rows).Select(i => new StewardEvent { Sequence = i, Text = new string('x', 1000) });
            var logged = new ConcurrentQueue<Exception>();
            using var response = await ExportAsync(events, logged, _ => { });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            string csv = await response.Content.ReadAsStringAsync();
            Assert.Equal(rows + 2, csv.Split("\r\n").Length); // header, rows, and the empty tail
            Assert.Empty(logged);
        }

        /// <summary>One export over a real listener, through KliveAPI's own request pipeline.</summary>
        private static async Task<HttpResponseMessage> ExportAsync(IEnumerable<StewardEvent> events,
            ConcurrentQueue<Exception> logged, Action<bool> disconnected)
        {
            var api = new ApiService();
            await api.CreateRoute("/export", async req =>
            {
                try
                {
                    await DemiurgeRoutes.SendHistoryCsvAsync(req, "history.csv", events, logged.Enqueue);
                    disconnected(req.Trace?.ClientDisconnected ?? false);
                }
                catch (Exception ex) { await req.ReturnResponse(ex.Message, code: HttpStatusCode.InternalServerError); }
            }, HttpMethod.Get, Perms.Public);

            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            using var listener = new HttpListener();
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            using var client = new HttpClient();
            Task<HttpResponseMessage> response = client.GetAsync($"http://127.0.0.1:{port}/export");
            HttpListenerContext context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await ((Task)typeof(ApiService).GetMethod("ProcessRequestAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(api, [context, 0L])!).WaitAsync(TimeSpan.FromSeconds(10));
            return await response.WaitAsync(TimeSpan.FromSeconds(10));
        }

        [Fact]
        public async Task ContainerReconcile_IsSpacedOnlyOnceOneHasSucceeded()
        {
            var routes = new DemiurgeRoutes(null!);
            int runs = 0;
            Task<bool> Attempt(bool ok) { Interlocked.Increment(ref runs); return Task.FromResult(ok); }

            // Start-up: desktops are not there yet, so each read tries again instead of trusting the snapshot.
            await routes.RefreshContainersCoalesced(() => Attempt(false));
            await routes.RefreshContainersCoalesced(() => Attempt(false));
            Assert.Equal(2, runs);

            // Reads arriving together share one attempt.
            var hold = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task first = routes.RefreshContainersCoalesced(() => { Interlocked.Increment(ref runs); return hold.Task; });
            Task second = routes.RefreshContainersCoalesced(() => Attempt(true));
            Assert.Same(first, second);
            hold.SetResult(true);
            await first;
            Assert.Equal(3, runs);

            // Once one has succeeded, the next waits for the interval.
            Assert.True(routes.RefreshContainersCoalesced(() => Attempt(true)).IsCompletedSuccessfully);
            Assert.Equal(3, runs);
        }

        [Theory]
        [InlineData(StewardStatus.Completed, true)]
        [InlineData(StewardStatus.Archived, true)]
        [InlineData(StewardStatus.Active, false)]
        [InlineData(StewardStatus.Planning, false)]
        [InlineData(StewardStatus.Paused, false)]
        [InlineData(StewardStatus.BudgetPaused, false)]
        public void Pause_RefusesFinishedAndShelvedStewards(StewardStatus status, bool refused)
            => Assert.Equal(refused, DemiurgeRoutes.PauseRefusal(status) != null);

        [Fact]
        public async Task LifecycleActions_OnOneSteward_RunOneAfterAnother()
        {
            var routes = new DemiurgeRoutes(null!);
            var order = new List<string>();
            using var pauseInside = new ManualResetEventSlim(false);
            using var releasePause = new ManualResetEventSlim(false);

            var pause = Task.Run(() => routes.WithLifecycleLock<bool>(null, "s-1", () =>
            {
                pauseInside.Set();
                releasePause.Wait(TimeSpan.FromSeconds(20));
                lock (order) order.Add("pause-end");
                return true;
            }));
            Assert.True(pauseInside.Wait(TimeSpan.FromSeconds(10)));

            var resume = Task.Run(() => routes.WithLifecycleLock<bool>(null, "s-1", () =>
            {
                lock (order) order.Add("resume");
                return true;
            }));
            // Another Steward is not held up.
            Assert.True(await Task.Run(() => routes.WithLifecycleLock(null, "s-2", () => true)).WaitAsync(TimeSpan.FromSeconds(10)));

            await Task.Delay(200);
            Assert.False(resume.IsCompleted);
            releasePause.Set();
            await Task.WhenAll(pause, resume).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(new[] { "pause-end", "resume" }, order);
        }

        [Fact]
        public void ApprovalButtons_AnswerOnlyToKlives()
        {
            Assert.True(StewardDiscordManager.MayAnswerApprovals(OmniPaths.KlivesDiscordAccountID));
            Assert.False(StewardDiscordManager.MayAnswerApprovals(OmniPaths.KlivesDiscordAccountID + 1));
        }

        [Fact]
        public void ReportSlots_SurviveARestart()
        {
            string dir = Path.Combine(Path.GetTempPath(), "p013-reports-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(dir, "report-schedule.json");
            try
            {
                var today = new DateOnly(2026, 12, 19);
                var first = new StewardReportScheduler(null!, null!, _ => { }, path);
                Assert.True(first.TryClaimSlot("s-1", morning: true, today));
                Assert.False(first.TryClaimSlot("s-1", morning: true, today));

                // A fresh scheduler, as after a deploy inside the report hour.
                var restarted = new StewardReportScheduler(null!, null!, _ => { }, path);
                Assert.False(restarted.TryClaimSlot("s-1", morning: true, today));
                Assert.True(restarted.TryClaimSlot("s-1", morning: false, today));
                Assert.True(restarted.TryClaimSlot("s-2", morning: true, today));
                Assert.True(restarted.TryClaimSlot("s-1", morning: true, today.AddDays(1)));
            }
            finally { try { Directory.Delete(dir, recursive: true); } catch { } }
        }

        [Fact]
        public void UnreadableReportSchedule_IsSetAsideNotOverwritten()
        {
            string dir = Path.Combine(Path.GetTempPath(), "p013-reports-" + Guid.NewGuid().ToString("N"));
            string path = Path.Combine(dir, "report-schedule.json");
            Directory.CreateDirectory(dir);
            try
            {
                File.WriteAllText(path, "{ not json");
                var logs = new List<string>();
                var scheduler = new StewardReportScheduler(null!, null!, logs.Add, path);
                Assert.True(scheduler.TryClaimSlot("s-1", morning: true, new DateOnly(2026, 12, 19)));
                string aside = Assert.Single(Directory.GetFiles(dir, "report-schedule.json.unreadable-*"));
                Assert.Equal("{ not json", File.ReadAllText(aside));
                Assert.Single(logs);
            }
            finally { try { Directory.Delete(dir, recursive: true); } catch { } }
        }
    }
}
