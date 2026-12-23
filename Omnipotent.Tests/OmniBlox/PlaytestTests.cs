using Newtonsoft.Json.Linq;
using Omnipotent.Services.OmniBlox;
using Omnipotent.Services.OmniBlox.Build;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Pipeline;
using Omnipotent.Services.OmniBlox.Pipeline.Tools;
using Omnipotent.Services.OmniBlox.Rbx;
using Omnipotent.Services.OmniBlox.Roblox;

namespace Omnipotent.Tests.OmniBlox
{
    /// <summary>
    /// The owner jumping into a game at any stage: playtest builds of the files as they are, of the last clean
    /// build or of an earlier one; publishing them to a private experience (never a live one); Studio files;
    /// the playtest log the builder reads; and Follow, which moves a running playtest onto each clean build.
    /// </summary>
    public class PlaytestTests
    {
        /// <summary>A studio whose one game has just built cleanly (r1) and is waiting for its tests.</summary>
        private static async Task<(StudioHarness H, string GameId)> BuiltGameAsync()
        {
            var h = new StudioHarness();
            await h.Harvester.RunOnceAsync(CancellationToken.None);
            PipelineEndToEndTests.ScriptResearch(h.Llm);
            PipelineEndToEndTests.ScriptBuild(h);
            await h.StepUntilAsync(() => h.Ctx.Store.Read(s => s.Games.Count) == 1 && h.OnlyGame().Stage == GameStage.Test);
            return (h, h.OnlyGame().GameId);
        }

        private static (string Server, string Client) Configs(byte[] placeXml)
        {
            var all = RbxFile.Read(placeXml).AllInstances().ToList();
            return (all.Single(i => i.Name == "Config" && i.Parent?.Name == "OmniKitServer").GetString("Source")!,
                all.Single(i => i.Name == "PublicConfig").GetString("Source")!);
        }

        private static bool Has(byte[] placeXml, string name) => RbxFile.Read(placeXml).AllInstances().Any(i => i.Name == name);

        [Fact]
        public async Task APlaytestBuild_SimulatesPurchasesSavesApartAndNeverCarriesTheLiveKey()
        {
            var (h, id) = await BuiltGameAsync();
            using var _ = h;

            var built = h.Ctx.Playtests.Build(id, "latest", Playtests.Roblox);
            Assert.True(built.Compile.Ok, string.Join("\n", built.Compile.Errors));
            Assert.Equal("r1", built.Label);
            Assert.Null(built.Note);
            var game = h.Game(id);
            Assert.False(string.IsNullOrEmpty(game.Playtest.Secret));
            var (server, client) = Configs(built.Compile.PlaceXml);
            Assert.Contains(game.Playtest.Secret, server);
            Assert.DoesNotContain(game.TelemetrySecret, server);
            Assert.Contains($"DataStore = \"OmniPlaytest_{id}_1\"", server);
            Assert.Contains("MemoryData = false", server);
            Assert.Contains("Build = \"r1\"", client);
            Assert.Contains("Where = \"roblox\"", client);
            Assert.DoesNotContain(game.Playtest.Secret, client);
            Assert.True(LuauSyntax.IsValid(server), server);
            Assert.True(LuauSyntax.IsValid(client), client);

            // The real build knows nothing of playtests.
            Assert.DoesNotContain("Playtest", Configs(h.Ctx.Compile(id).PlaceXml).Server);

            // Studio has no DataStores for a place file, so its saves stay in memory.
            var studio = h.Ctx.Playtests.Build(id, "latest", Playtests.Studio);
            Assert.Contains("MemoryData = true", Configs(studio.Compile.PlaceXml).Server);
            Assert.NotEqual(built.Fingerprint, studio.Fingerprint);
            Assert.Equal(built.Fingerprint, h.Ctx.Playtests.Build(id, "r1", Playtests.Roblox).Fingerprint);
            Assert.Equal("Lava Forest Obby r1.rbxlx", Playtests.FileName(game, built.Label));
        }

        [Fact]
        public async Task AnyBuildCanBePlayed_TheFilesNow_TheLastCleanOne_OrAnEarlierOne()
        {
            var (h, id) = await BuiltGameAsync();
            using var _ = h;
            var ws = h.Ctx.Workspace(id);

            ws.WriteFile("src/server/RisingLava.server.luau", "print('the lava rises')\n");
            var wip = h.Ctx.Playtests.Build(id, "latest", Playtests.Roblox);
            Assert.Equal("r1+", wip.Label);
            Assert.True(Has(wip.Compile.PlaceXml, "RisingLava"));

            // Mid-edit, a file that does not parse: "latest" plays the last clean build, "current" says why it cannot.
            ws.WriteFile("src/server/Broken.server.luau", "local x = (\n");
            var fallback = h.Ctx.Playtests.Build(id, "latest", Playtests.Roblox);
            Assert.Equal("r1", fallback.Label);
            Assert.Contains("do not compile", fallback.Note);
            Assert.False(Has(fallback.Compile.PlaceXml, "RisingLava"));
            var broken = Assert.Throws<PlaytestException>(() => h.Ctx.Playtests.Build(id, "current", Playtests.Roblox));
            Assert.Equal(PlaytestProblem.DoesNotCompile, broken.Problem);
            Assert.Contains("Broken.server.luau", broken.Message);

            // The next clean build, and r1 is still there to play as it was.
            ws.DeleteFile("src/server/Broken.server.luau");
            Assert.True((await BuildTools.RunBuildAsync(h.Ctx, id, CancellationToken.None)).Ok);
            Assert.Equal("r2", h.Ctx.Playtests.Build(id, "latest", Playtests.Roblox).Label);
            Assert.False(Has(h.Ctx.Playtests.Build(id, "r1", Playtests.Roblox).Compile.PlaceXml, "RisingLava"));
            Assert.True(Has(h.Ctx.Playtests.Build(id, "2", Playtests.Roblox).Compile.PlaceXml, "RisingLava"));
            Assert.Equal(PlaytestProblem.NoSuchBuild, Assert.Throws<PlaytestException>(() => h.Ctx.Playtests.Build(id, "r9", Playtests.Roblox)).Problem);
            Assert.Equal(PlaytestProblem.NoSuchBuild, Assert.Throws<PlaytestException>(() => h.Ctx.Playtests.Build(id, "newest", Playtests.Roblox)).Problem);

            // Research has no world yet.
            string fresh = h.Orchestrator.StartGame();
            Assert.Equal(PlaytestProblem.NoWorld, Assert.Throws<PlaytestException>(() => h.Ctx.Playtests.Build(fresh, "latest", Playtests.Studio)).Problem);
        }

        [Fact]
        public async Task PlayingInRoblox_PublishesToTheGamesPrivateExperience_AndMovesItsServerOntoIt()
        {
            var (h, id) = await BuiltGameAsync();
            using var _ = h;
            var access = h.Ctx.Playtests.Describe(h.Game(id));
            Assert.True(access.Available);
            Assert.True(access.OwnExperience);
            Assert.Equal(2002, access.Slot!.PlaceId); // the builder's run_tests already took the game's own experience

            var first = await h.Ctx.Playtests.PublishAsync(id, "latest", fresh: false, followed: false, CancellationToken.None);
            Assert.False(first.Reused);
            Assert.Equal("https://www.roblox.com/games/start?placeId=2002", first.JoinUrl);
            Assert.Equal("r1", first.Publish.Build);
            Assert.True(first.Publish.ServersRestarted);
            Assert.Empty(first.Warnings);
            Assert.Contains(h.Roblox.Requests, r => r.Method == "POST" && r.Url.Contains("/universes/v1/1001/places/2002/versions?versionType=Published"));
            Assert.Contains(h.Roblox.Requests, r => r.Method == "POST" && r.Url.EndsWith("/cloud/v2/universes/1001:restartServers"));
            var game = h.Game(id);
            Assert.Equal(2002, game.Slot!.PlaceId);
            Assert.Equal(first.Publish.Version, game.Playtest.LastPublish!.Version);
            Assert.Null(game.Publish.LastPublishedVersion); // a playtest is not a release
            Assert.False(game.Publish.IsPublic);
            Assert.Contains(h.Ctx.Store.Read(s => s.Events.ToList()), e => e.Kind == "playtest.published" && e.GameId == id);

            // Rejoining the same build sends nothing, so a running server is left alone.
            int requests = h.Roblox.Requests.Count;
            var again = await h.Ctx.Playtests.PublishAsync(id, "latest", false, false, CancellationToken.None);
            Assert.True(again.Reused);
            Assert.Equal(requests, h.Roblox.Requests.Count);

            // Starting fresh is a new save store, so a new build.
            var fresh = await h.Ctx.Playtests.PublishAsync(id, "latest", fresh: true, followed: false, CancellationToken.None);
            Assert.False(fresh.Reused);
            Assert.Equal(2, h.Game(id).Playtest.SaveSlot);

            // A key without universe:write still publishes; the owner is told to rejoin.
            h.Roblox.RestartRefused = true;
            h.Ctx.Workspace(id).WriteFile("src/server/RisingLava.server.luau", "print('the lava rises')\n");
            var unmoved = await h.Ctx.Playtests.PublishAsync(id, "latest", false, false, CancellationToken.None);
            Assert.Equal("r1+", unmoved.Publish.Build);
            Assert.False(unmoved.Publish.ServersRestarted);
            Assert.Contains(unmoved.Warnings, w => w.Contains("rejoin"));
        }

        [Fact]
        public async Task APublicGame_IsOnlyEverPlayedInThePlaytestExperience()
        {
            var (h, id) = await BuiltGameAsync();
            using var _ = h;
            h.Ctx.Update(id, g =>
            {
                g.Stage = GameStage.Live;
                g.Publish.IsPublic = true;
                g.Slot = new ExperienceSlot { UniverseId = 1001, PlaceId = 2002 };
            });
            var closed = h.Ctx.Playtests.Describe(h.Game(id));
            Assert.False(closed.Available);
            Assert.Contains("OmniBlox_PlaytestSlot", closed.Reason);
            var refused = await Assert.ThrowsAsync<PlaytestException>(() => h.Ctx.Playtests.PublishAsync(id, "latest", false, false, CancellationToken.None));
            Assert.Equal(PlaytestProblem.NoRoblox, refused.Problem);

            h.Ctx.Settings.PlaytestSlot = new ExperienceSlot { UniverseId = 3003, PlaceId = 4004 };
            int before = h.Roblox.Requests.Count; // the builder's engine runs saved test versions there earlier
            var result = await h.Ctx.Playtests.PublishAsync(id, "latest", false, false, CancellationToken.None);
            Assert.Equal("https://www.roblox.com/games/start?placeId=4004", result.JoinUrl);
            Assert.False(result.Publish.OwnExperience);
            Assert.Equal(id, h.Ctx.Store.Read(s => s.Studio.PlaytestSlot!.GameId));
            Assert.DoesNotContain(h.Roblox.Requests.Skip(before), r => r.Url.Contains("/places/2002/versions") || r.Url.Contains("/universes/1001:"));

            // The page shows the link while this game is what the playtest experience runs.
            var view = JObject.Parse(OmniBloxViews.Serialize(OmniBloxViews.GameDetail(h.Ctx, id)!));
            Assert.Equal(result.JoinUrl, (string?)view["Playtest"]!["JoinUrl"]);
            Assert.Equal(4004, (long?)view["Playtest"]!["Roblox"]!["PlaceId"]);
            Assert.Equal("", (string?)view["Game"]!["Playtest"]!["Secret"]);
            Assert.DoesNotContain(h.Game(id).Playtest.Secret, view.ToString());
        }

        [Fact]
        public async Task WithoutAKey_TheGameStillOpensInStudio()
        {
            var (h, id) = await BuiltGameAsync();
            using var _ = h;
            h.Ctx.Settings.ApiKey = null;
            var access = h.Ctx.Playtests.Describe(h.Game(id));
            Assert.False(access.Available);
            Assert.Contains("Open in Studio works without it", access.Reason);
            Assert.True(h.Ctx.Playtests.Build(id, "latest", Playtests.Studio).Compile.Ok);
            await Assert.ThrowsAsync<PlaytestException>(() => h.Ctx.Playtests.PublishAsync(id, "latest", false, false, CancellationToken.None));
        }

        [Fact]
        public async Task WhatAPlaytestReports_StaysOutOfTheGamesNumbers_AndReachesTheBuilder()
        {
            var (h, id) = await BuiltGameAsync();
            using var _ = h;
            const string error = "ServerScriptService.Lava:3: attempt to index nil with 'Position'";
            var payload = JObject.FromObject(new
            {
                game = id,
                server = "srv-1",
                players = 1,
                build = "r1",
                where = "roblox",
                events = new object[]
                {
                    new { n = "session_start", s = "a" },
                    new { n = "funnel", s = "a", f = new { funnel = "Obby", step = 2.0, name = "Stage 2" } },
                    new { n = "funnel", s = "a", f = new { funnel = "Obby", step = 3.0, name = "Stage 3" } },
                    new { n = "death", s = "a" },
                    new { n = "death", s = "a" },
                    new { n = "economy", s = "a", f = new { flow = "Source", amount = 50.0, balance = 50.0, reason = "Stage" } },
                    new { n = "purchase", s = "a", f = new { key = "skip", kind = "product", robux = 0, test = true } },
                    new { n = "feedback", s = "a", f = new { rating = 2.0, reason = "too_hard" } },
                    new { n = "feedback", s = "a", f = new { rating = 9.0, reason = "made up" } },
                    new { n = "error", f = new { message = error, source = "ServerScriptService.Lava", count = 1.0 } },
                    new { n = "daily_reward", s = "a", f = new { streak = 1, amount = 25 } },
                    new { n = "heartbeat", f = new { players = 1.0 } },
                },
            });
            Assert.Equal(12, h.Ctx.Playtests.Ingest(id, payload, h.Now));
            h.Ctx.Playtests.Ingest(id, JObject.FromObject(new { server = "srv-1", players = 1, events = new object[] { new { n = "error", f = new { message = error, count = 25.0 } } } }), h.Now.AddSeconds(30));

            var session = h.Game(id).Playtest.Sessions.Single();
            Assert.Equal("roblox", session.Where);
            Assert.Equal("r1", session.Build);
            Assert.Equal(1, session.Joins);
            Assert.Equal(3, session.FurthestStep);
            Assert.Equal("Stage 3", session.FurthestStepName);
            Assert.Equal(2, session.Deaths);
            Assert.Equal(50, session.Earned);
            Assert.Equal(new[] { "skip" }, session.TestPurchases);
            Assert.Equal(2, session.Feedback.Single().Rating);
            Assert.Equal(25, session.Errors.Single().Count);
            Assert.Equal(1, session.Actions["daily_reward"]);
            Assert.True(h.Ctx.Playtests.IsPlaying(h.Game(id)));
            Assert.Equal(0, h.Ctx.Telemetry.Summarize(id, h.Now.AddDays(-1)).Events);
            Assert.Equal(0, h.Game(id).Stats.Telemetry.Events);

            string briefing = Briefing.Build(h.Game(id), h.Ctx);
            Assert.Contains("The owner playtested r1", briefing);
            Assert.Contains("reached Stage 3", briefing);
            Assert.Contains("test-bought skip", briefing);
            Assert.Contains("Okay (too hard)", briefing);
            Assert.Contains(error + " [ServerScriptService.Lava] ×25", briefing);

            // A Studio run is a session of its own; an old playtest drops out of the briefing.
            h.Ctx.Playtests.Ingest(id, JObject.FromObject(new { server = "studio-1", players = 1, build = "r1+", where = "studio", events = new object[] { new { n = "session_start", s = "b" } } }), h.Now.AddMinutes(1));
            Assert.Equal(2, h.Game(id).Playtest.Sessions.Count);
            Assert.Equal("studio", h.Game(id).Playtest.Sessions[^1].Where);
            h.Now = h.Now.AddDays(4);
            Assert.DoesNotContain("The owner playtested", Briefing.Build(h.Game(id), h.Ctx));
            Assert.False(h.Ctx.Playtests.IsPlaying(h.Game(id)));
        }

        // ─────────────── jobs: the click starts it, the page watches it ───────────────

        /// <summary>Holds Roblox's answer to the next place upload until released (and hears when it has the file).</summary>
        private static (Task Arrived, TaskCompletionSource Release) HoldUpload(StudioHarness h)
        {
            var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            h.Roblox.OnRequest = async (_, url, _) =>
            {
                if (!url.Contains("/versions?versionType=Published")) return;
                arrived.TrySetResult();
                await release.Task;
            };
            return (arrived.Task, release);
        }

        private static readonly TimeSpan Soon = TimeSpan.FromSeconds(30);

        [Fact]
        public async Task APlaytestJob_SaysHowFarItIs_AndASecondClickJoinsIt()
        {
            var (h, id) = await BuiltGameAsync();
            using var _ = h;
            Assert.Null(h.Ctx.Playtests.Job(id));
            var (arrived, release) = HoldUpload(h);

            var (job, joined) = h.Ctx.Playtests.Start(id, "latest", fresh: false);
            Assert.False(joined);
            await arrived.WaitAsync(Soon);

            // Roblox has the whole file and has not answered yet.
            var at = job.Progress();
            Assert.Equal("running", at.State);
            Assert.Equal("process", at.Stage);
            Assert.Equal("r1", at.Build);
            Assert.Equal(at.Objects!.Total, at.Objects.Done);
            Assert.True(at.Objects.Total > 0);
            Assert.True(at.Upload!.Total > 10_000);
            Assert.Equal(at.Upload.Total, at.Upload.Sent);
            Assert.Equal(1, at.Upload.Attempt);
            Assert.InRange(at.Percent, 90, 95);
            Assert.True(at.CanCancel);

            // Another click, another tab: the same one, not a second upload.
            var (same, again) = h.Ctx.Playtests.Start(id, "r1", fresh: true);
            Assert.True(again);
            Assert.Same(job, same);
            Assert.Same(job, h.Ctx.Playtests.Job(id));

            release.SetResult();
            await job.Work.WaitAsync(Soon);
            var done = job.Progress();
            Assert.Equal("done", done.State);
            Assert.Equal(100, done.Percent);
            Assert.False(done.CanCancel);
            Assert.Equal(new[] { "build", "experience", "upload", "process", "restart" }, done.Stages.Select(s => s.Stage));
            Assert.Equal("https://www.roblox.com/games/start?placeId=2002", job.Result!.JoinUrl);
            Assert.True(h.Game(id).Playtest.SaveSlot <= 1); // the joined click's "fresh" started nothing over
            Assert.Single(h.Roblox.Requests, r => r.Url.Contains("versionType=Published"));

            var view = JObject.Parse(OmniBloxViews.Serialize(OmniBloxRoutes.JobView(job, "Lava Forest Obby")));
            Assert.Equal("done", (string?)view["state"]);
            Assert.Equal("Lava Forest Obby", (string?)view["title"]);
            Assert.Equal(job.Result.JoinUrl, (string?)view["result"]!["joinUrl"]);
            Assert.Equal("r1", (string?)view["result"]!["build"]);

            // Playing again starts a new job, which finds the build already there.
            h.Roblox.OnRequest = null;
            var (next, _) = h.Ctx.Playtests.Start(id, "latest", fresh: false);
            Assert.NotSame(job, next);
            await next.Work.WaitAsync(Soon);
            Assert.True(next.Result!.Reused);
            Assert.Equal(100, next.Progress().Percent);
        }

        [Fact]
        public async Task ACancelledPlaytest_StopsWhereItIs_AndTheNextOneStillWorks()
        {
            var (h, id) = await BuiltGameAsync();
            using var _ = h;
            var (arrived, release) = HoldUpload(h);
            var (job, _) = h.Ctx.Playtests.Start(id, "latest", fresh: false);
            await arrived.WaitAsync(Soon);

            Assert.True(job.Cancel());
            Assert.False(job.Progress().CanCancel);
            release.SetCanceled();
            await job.Work.WaitAsync(Soon);
            Assert.Equal("cancelled", job.Progress().State);
            Assert.Null(job.Result);
            Assert.Null(h.Game(id).Playtest.LastPublish);
            Assert.False(job.Cancel()); // it has ended

            h.Roblox.OnRequest = null;
            var (next, joined) = h.Ctx.Playtests.Start(id, "latest", fresh: false);
            Assert.False(joined);
            await next.Work.WaitAsync(Soon);
            Assert.Equal("done", next.Progress().State);
        }

        [Fact]
        public async Task AFailedPlaytest_SaysWhy()
        {
            var (h, id) = await BuiltGameAsync();
            using var _ = h;
            h.Roblox.RefusePlaceUploads = true;
            var (job, _) = h.Ctx.Playtests.Start(id, "latest", fresh: false);
            await job.Work.WaitAsync(Soon);
            var failed = job.Progress();
            Assert.Equal("failed", failed.State);
            Assert.Contains("Roblox did not take the build", failed.Error);
            Assert.Contains("unauthorized", failed.Error, StringComparison.OrdinalIgnoreCase);

            var (missing, _) = h.Ctx.Playtests.Start(id, "r9", fresh: false);
            await missing.Work.WaitAsync(Soon);
            Assert.Contains("There is no r9", missing.Progress().Error);
            Assert.Equal("build", missing.Progress().Stage);
        }

        [Fact]
        public async Task APlaytestBehindAnother_SaysWhatItWaitsFor()
        {
            var (h, id) = await BuiltGameAsync();
            using var _ = h;
            h.Ctx.Settings.PlaytestSlot = new ExperienceSlot { UniverseId = 3003, PlaceId = 4004 };
            var (arrived, release) = HoldUpload(h);
            var (job, _) = h.Ctx.Playtests.Start(id, "latest", fresh: false);
            await arrived.WaitAsync(Soon);

            // The untracked route (and Follow) shares the way into Roblox; so would another game's job.
            var second = new PlaytestJob(id, "latest", fresh: false);
            var publishing = Task.Run(() => h.Ctx.Playtests.PublishAsync(id, "latest", false, false, CancellationToken.None, second));
            var until = DateTime.UtcNow + Soon;
            while (second.Progress().Stage != "experience" && DateTime.UtcNow < until) await Task.Delay(20);
            Assert.Equal("experience", second.Progress().Stage);
            Assert.Contains("Waiting for the playtest before this one", second.Progress().Detail);

            release.SetResult();
            Assert.True((await publishing.WaitAsync(Soon)).Reused);
            await job.Work.WaitAsync(Soon);
            Assert.Null(second.Progress().Detail);
        }

        // ─────────────── uploads ───────────────

        /// <summary>A connection that takes an upload at its own pace: <paramref name="pace"/> runs after every piece.</summary>
        private sealed class SlowConnection(Func<long, CancellationToken, Task> pace) : HttpMessageHandler
        {
            public int Tries;

            private sealed class Paced(Func<long, CancellationToken, Task> pace) : Stream
            {
                private long taken;
                public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default) => await pace(taken += buffer.Length, ct);
                public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) => WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();
                public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
                public override void Flush() { }
                public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
                public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
                public override void SetLength(long value) => throw new NotSupportedException();
                public override bool CanRead => false;
                public override bool CanSeek => false;
                public override bool CanWrite => true;
                public override long Length => taken;
                public override long Position { get => taken; set => throw new NotSupportedException(); }
            }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Tries++;
                await request.Content!.CopyToAsync(new Paced(pace), ct);
                return new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("{\"versionNumber\":5}", System.Text.Encoding.UTF8, "application/json") };
            }
        }

        private static RobloxCloudClient CloudOver(SlowConnection connection, TimeSpan stall, TimeSpan answer) =>
            new(new RobloxHttp(new HttpClient(connection), () => DateTime.UtcNow, (_, _) => Task.CompletedTask) { UploadStall = stall, AnswerWithin = answer }, () => "k", (_, _) => Task.CompletedTask);

        private const int Pieces = 10;
        private static readonly byte[] Place = new byte[Pieces * 64 * 1024];

        [Fact]
        public async Task ASlowUpload_IsNotCutOffWhileItMoves()
        {
            // Ten pieces of 100 ms each against a 600 ms limit: it takes longer than the limit, and never stops for as long.
            var connection = new SlowConnection((_, ct) => Task.Delay(100, ct));
            var steps = new List<UploadStep>();
            var published = await CloudOver(connection, TimeSpan.FromMilliseconds(600), TimeSpan.FromMilliseconds(600))
                .PublishPlaceAsync(1, 2, Place, isXml: true, publish: true, CancellationToken.None, steps.Add);
            Assert.Equal(5, published.VersionNumber);
            Assert.Equal(1, connection.Tries);
            Assert.Equal(Enumerable.Range(0, Pieces + 1).Select(i => i * 64L * 1024), steps.Select(s => s.Sent));
            Assert.All(steps, s => Assert.Equal((1, Place.Length), (s.Attempt, (int)s.Total)));
        }

        [Fact]
        public async Task AnUploadThatStops_IsTriedAgain_ThenSaysSo()
        {
            var connection = new SlowConnection((taken, ct) => taken > 3 * 64 * 1024 ? Task.Delay(Timeout.Infinite, ct) : Task.CompletedTask);
            var steps = new List<UploadStep>();
            var ex = await Assert.ThrowsAsync<TaskCanceledException>(() => CloudOver(connection, TimeSpan.FromMilliseconds(150), Soon)
                .PublishPlaceAsync(1, 2, Place, isXml: true, publish: true, CancellationToken.None, steps.Add));
            Assert.Contains("the upload stopped after 0.2 of 0.6 MB", ex.Message);
            Assert.Equal(4, connection.Tries);
            Assert.Null(steps.First(s => s.Attempt == 1).Problem);
            Assert.Contains("the upload stopped", steps.First(s => s.Attempt == 2).Problem);
            Assert.StartsWith("Could not reach Roblox: the upload stopped", Playtests.Explain(ex));

            // The caller's own cancellation is not a failure to be tried again.
            using var cancel = new CancellationTokenSource(TimeSpan.FromMilliseconds(50));
            var asked = new SlowConnection((_, ct) => Task.Delay(Timeout.Infinite, ct));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CloudOver(asked, Soon, Soon).PublishPlaceAsync(1, 2, Place, true, true, cancel.Token));
            Assert.Equal(1, asked.Tries);
        }

        [Fact]
        public async Task TheWorldCatalog_IsRebuiltBehindItsReaders()
        {
            using var h = new StudioHarness();
            TestModels.Seed(h.Ctx.Library);
            h.Ctx.CatalogRefreshAfter = TimeSpan.FromMinutes(10);
            var first = h.Ctx.Catalog();
            h.Ctx.Library.MarkRejected(TestModels.Oak, "a test");
            Assert.Same(first, h.Ctx.Catalog()); // changed, but too soon to rebuild
            h.Now += TimeSpan.FromMinutes(11);
            Assert.Same(first, h.Ctx.Catalog()); // the old one answers while the new one is built
            await h.Ctx.CatalogRefresh.WaitAsync(Soon);
            Assert.NotSame(first, h.Ctx.Catalog());
        }

        [Fact]
        public async Task Follow_MovesTheOwnersRunningPlaytestOntoEachCleanBuild()
        {
            var (h, id) = await BuiltGameAsync();
            using var _ = h;
            h.Ctx.Playtests.FollowGap = TimeSpan.Zero;
            await h.Ctx.Playtests.PublishAsync(id, "latest", false, false, CancellationToken.None);
            h.Ctx.Playtests.SetFollow(id, true);
            var ws = h.Ctx.Workspace(id);
            int Restarts() => h.Roblox.Requests.Count(r => r.Url.EndsWith(":restartServers"));

            // Nobody is in the playtest: a clean build stays where it is.
            ws.WriteFile("src/server/RisingLava.server.luau", "print('the lava rises')\n");
            Assert.True((await BuildTools.RunBuildAsync(h.Ctx, id, CancellationToken.None)).Ok);
            await h.Ctx.Playtests.FollowTask;
            Assert.Equal("r1", h.Game(id).Playtest.LastPublish!.Build);
            Assert.Equal(1, Restarts());

            // The owner is in (their server reports a player): the next clean build follows them.
            h.Ctx.Playtests.Ingest(id, JObject.FromObject(new { server = "srv-1", players = 1, build = "r1", where = "roblox", events = new object[] { new { n = "heartbeat" } } }), h.Now);
            ws.WriteFile("src/server/RisingLava.server.luau", "print('the lava rises faster')\n");
            Assert.True((await BuildTools.RunBuildAsync(h.Ctx, id, CancellationToken.None)).Ok);
            await h.Ctx.Playtests.FollowTask;
            var last = h.Game(id).Playtest.LastPublish!;
            Assert.Equal("r3", last.Build);
            Assert.True(last.Followed);
            Assert.Equal(2, Restarts());

            // Follow off: builds stay put again.
            h.Ctx.Playtests.SetFollow(id, false);
            ws.WriteFile("src/server/RisingLava.server.luau", "print('the lava cools')\n");
            Assert.True((await BuildTools.RunBuildAsync(h.Ctx, id, CancellationToken.None)).Ok);
            await h.Ctx.Playtests.FollowTask;
            Assert.Equal("r3", h.Game(id).Playtest.LastPublish!.Build);
            Assert.Equal(2, Restarts());
        }
    }
}
