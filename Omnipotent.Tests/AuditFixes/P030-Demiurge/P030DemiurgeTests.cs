using System.Net.WebSockets;
using System.Text;
using Newtonsoft.Json;
using Omnipotent.Data_Handling;
using Omnipotent.Services.Demiurge;

namespace Omnipotent.Tests.AuditFixes.P030_Demiurge
{
    [Collection("DemiurgeSerial")]
    public class P030EventStreamTests
    {
        private sealed class FakeSocket : WebSocket
        {
            private readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private WebSocketState state = WebSocketState.Open;
            public readonly List<string> Sent = new();
            public override WebSocketCloseStatus? CloseStatus => null;
            public override string? CloseStatusDescription => null;
            public override WebSocketState State => state;
            public override string? SubProtocol => null;
            public override void Abort() { state = WebSocketState.Aborted; closed.TrySetResult(); }
            public override Task CloseAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) { state = WebSocketState.Closed; closed.TrySetResult(); return Task.CompletedTask; }
            public override Task CloseOutputAsync(WebSocketCloseStatus s, string? d, CancellationToken ct) => CloseAsync(s, d, ct);
            public override void Dispose() { }
            public override async Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken ct)
            {
                await closed.Task;
                return new WebSocketReceiveResult(0, WebSocketMessageType.Close, true);
            }
            public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType t, bool end, CancellationToken ct)
            {
                lock (Sent) Sent.Add(Encoding.UTF8.GetString(buffer.Array!, buffer.Offset, buffer.Count));
                return Task.CompletedTask;
            }
            public int Pings { get { lock (Sent) return Sent.Count(m => m.Contains("ping")); } }
            public void Close() { state = WebSocketState.Closed; closed.TrySetResult(); }
        }

        [Fact]
        public async Task IdleHeartbeats_DoNotSwallowTheNextEvents()
        {
            var log = new StewardEventLogStore(_ => { });
            var broadcaster = new StewardEventBroadcaster(log, _ => { }) { HeartbeatInterval = TimeSpan.FromMilliseconds(40) };
            string pid = "test_" + Guid.NewGuid().ToString("N");
            var socket = new FakeSocket();
            var handler = broadcaster.HandleAsync(socket, pid, 0, (_, _) => Array.Empty<StewardEvent>());

            // Several heartbeats fire while the read waits.
            for (int i = 0; i < 100 && socket.Pings < 4; i++) await Task.Delay(20);
            Assert.True(socket.Pings >= 4);

            for (int i = 1; i <= 3; i++)
                log.Append(new StewardEvent { StewardID = pid, Type = StewardEventTypes.Status, Text = "e" + i });

            for (int i = 0; i < 100; i++)
            {
                lock (socket.Sent) if (socket.Sent.Count(m => m.Contains("\"kind\":\"event\"")) >= 3) break;
                await Task.Delay(20);
            }
            lock (socket.Sent)
            {
                var events = socket.Sent.Where(m => m.Contains("\"kind\":\"event\"")).ToList();
                Assert.Equal(3, events.Count);
                Assert.Contains("e1", events[0]);
                Assert.Contains("e3", events[2]);
            }
            socket.Close();
            await handler.WaitAsync(TimeSpan.FromSeconds(5));
        }

        [Fact]
        public void OldCursorRead_AndLedger_AreCorrectAcrossLaterAppends()
        {
            var writer = new StewardEventLogStore(_ => { });
            string pid = "test_" + Guid.NewGuid().ToString("N");
            for (int i = 1; i <= 300; i++)
                writer.Append(new StewardEvent { StewardID = pid, Type = StewardEventTypes.Status, Text = "e" + i });
            StewardExternalActions.Record(writer, pid, null, null, "commander", "email_sent", "a@example.com", "hello", "msg 1");

            var reader = new StewardEventLogStore(_ => { }); // cold, as after a restart
            var page = reader.ReadSince(pid, 0, 50);
            Assert.Equal(50, page.Count);
            Assert.Equal(1, page[0].Sequence);
            Assert.Equal(1, reader.FullIndexBuilds);

            Assert.Contains("a@example.com", StewardExternalActions.DescribeForPrompt(reader, pid));
            reader.Append(new StewardEvent { StewardID = pid, Type = StewardEventTypes.Status, Text = "late" });
            StewardExternalActions.Record(reader, pid, null, null, "commander", "account_created", "site.example", "signup", "page");
            Assert.True(StewardExternalActions.AlreadyRecorded(reader, pid, "account_created", "site.example"));
            Assert.Equal(2, reader.ListExternalActions(pid).Count);

            var after = reader.ReadSince(pid, 290, 500);
            Assert.Equal(new long[] { 291, 292, 293, 294, 295, 296, 297, 298, 299, 300, 301, 302, 303 }, after.Select(e => e.Sequence).ToArray());
            Assert.Equal(1, reader.FullIndexBuilds);
        }

        [Fact]
        public void Ledger_DoesNotBuildTheFullIndex()
        {
            var writer = new StewardEventLogStore(_ => { });
            string pid = "test_" + Guid.NewGuid().ToString("N");
            writer.Append(new StewardEvent { StewardID = pid, Type = StewardEventTypes.Status, Text = "mentions external-action in text" });
            StewardExternalActions.Record(writer, pid, null, null, "commander", "email_sent", "b@example.com", "", "id");
            var reader = new StewardEventLogStore(_ => { });
            var ledger = reader.ListExternalActions(pid);
            Assert.Single(ledger);
            Assert.Equal(0, reader.FullIndexBuilds);
        }
    }

    [Collection("DemiurgeSerial")]
    public class P030CouncilTests
    {
        // Creates the directory: some tests write a file before any store exists to do it.
        private static string PathFor(string pid) =>
            Path.Combine(Directory.CreateDirectory(OmniPaths.GetPath(OmniPaths.GlobalPaths.DemiurgeCouncilsDirectory)).FullName, pid + ".councils.json");

        private static CouncilSession Session(string pid, string topic, DateTime? created = null) => new()
        {
            StewardID = pid, CouncilID = Guid.NewGuid().ToString("N"), Topic = topic, WakeID = "w",
            Status = CouncilStatus.Completed, CreatedAt = created ?? DateTime.UtcNow,
        };

        [Fact]
        public void DamagedFile_KeepsItsReadableRecords_AndTheOriginal()
        {
            var store = new StewardCouncilStore(_ => { });
            string pid = "test_" + Guid.NewGuid().ToString("N");
            string path = PathFor(pid);
            var good1 = JsonConvert.SerializeObject(Session(pid, "one"));
            var good2 = JsonConvert.SerializeObject(Session(pid, "two"));
            string damaged = "[" + good1 + ",{\"CouncilID\":\"x\",\"Status\":\"NoSuchStatus\"}," + good2 + ",{\"CouncilID\":\"cut";
            File.WriteAllText(path, damaged);

            store.Create(Session(pid, "three"));

            var topics = store.List(pid).Select(s => s.Topic).OrderBy(t => t).ToList();
            Assert.Equal(new[] { "one", "three", "two" }, topics);
            var aside = Directory.GetFiles(Path.GetDirectoryName(path)!, pid + ".councils.json.corrupt-*");
            Assert.Single(aside);
            Assert.Equal(damaged, File.ReadAllText(aside[0]));
        }

        [Fact]
        public void UnreadableFile_IsNotOverwritten()
        {
            var store = new StewardCouncilStore(_ => { });
            string pid = "test_" + Guid.NewGuid().ToString("N");
            var first = store.Create(Session(pid, "kept"));
            string path = PathFor(pid);
            string before = File.ReadAllText(path);
            var fresh = new StewardCouncilStore(_ => { }); // no cached copy

            using (new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Throws<CouncilStoreUnavailableException>(() => fresh.Create(Session(pid, "new")));
                var running = Session(pid, "guarded");
                running.InputFingerprint = "f";
                Assert.Null(fresh.TryCreateWithGuards(running, 5, 5, out string? reason));
                Assert.False(string.IsNullOrWhiteSpace(reason));
                first.Topic = "changed";
                fresh.Update(first); // logged, not thrown
            }
            Assert.Equal(before, File.ReadAllText(path));
        }

        [Fact]
        public async Task FileHeldForAMoment_IsReadAgain_NotReportedEmpty()
        {
            string pid = "test_" + Guid.NewGuid().ToString("N");
            var stored = Session(pid, "topic");
            File.WriteAllText(PathFor(pid), JsonConvert.SerializeObject(new[] { stored }));
            var held = new FileStream(PathFor(pid), FileMode.Open, FileAccess.Read, FileShare.None);
            var get = Task.Run(() => new StewardCouncilStore(_ => { }).Get(pid, stored.CouncilID));
            await Task.Delay(40);
            held.Dispose();
            Assert.NotNull(await get);
        }

        [Fact]
        public void RunningCouncilFromBeforeTheRestart_IsMarkedInterrupted_AndNoLongerBlocks()
        {
            string pid = "test_" + Guid.NewGuid().ToString("N");
            var stale = Session(pid, "topic", DateTime.UtcNow.AddYears(-5));
            stale.CreatedAt = System.Diagnostics.Process.GetCurrentProcess().StartTime.ToUniversalTime().AddMinutes(-1);
            stale.Status = CouncilStatus.Running;
            stale.InputFingerprint = "fp";
            File.WriteAllText(PathFor(pid), JsonConvert.SerializeObject(new[] { stale }));

            var store = new StewardCouncilStore(_ => { });
            var loaded = store.Get(pid, stale.CouncilID)!;
            Assert.Equal(CouncilStatus.Failed, loaded.Status);
            Assert.Contains("restarted", loaded.Error);

            var again = Session(pid, "topic");
            again.Status = CouncilStatus.Running;
            again.InputFingerprint = "fp";
            again.WakeID = "other";
            Assert.NotNull(store.TryCreateWithGuards(again, 5, 5, out _));
            // A council of this process stays Running.
            Assert.Equal(CouncilStatus.Running, new StewardCouncilStore(_ => { }).Get(pid, again.CouncilID)!.Status);
        }

        [Fact]
        public async Task Runner_SharesOneSystemPrompt_AndEndsEverySession()
        {
            var systems = new List<string?>();
            var ended = new List<string>();
            var runner = new StewardCouncilRunner(new StewardCouncilStore(_ => { }), new StewardEventLogStore(_ => { }), _ => { })
            {
                QueryAsync = (pid, sid, sys, user, routes, max, ct) =>
                {
                    lock (systems) systems.Add(sys);
                    return Task.FromResult<CouncilTurn?>(new CouncilTurn(true, "text " + sid, 1, 1, null, 0));
                },
                ContinueAsync = (pid, sid, user, routes, max, ct) =>
                    Task.FromResult<CouncilTurn?>(new CouncilTurn(true, "rebuttal", 1, 1, null, 0)),
                EndSession = sid => { lock (ended) ended.Add(sid); },
            };
            string pid = "test_" + Guid.NewGuid().ToString("N");
            var steward = new Steward { StewardID = pid, Name = "t", Goal = "g", Status = StewardStatus.Planning, TokenBudgetUsd = 10 };
            var session = await runner.ConveneAsync(steward, "w1", "Topic", "THE BRIEFING", null, "routine", "decision",
                "m", 5, 10, CancellationToken.None);

            Assert.Equal(CouncilStatus.Completed, session.Status);
            Assert.Equal(4, systems.Count); // three seats + chair
            Assert.Single(systems.Distinct());
            Assert.Contains("THE BRIEFING", systems[0]);
            Assert.Equal(4, ended.Distinct().Count());
            Assert.Contains(ended, sid => sid.EndsWith("-chair"));
        }
    }

    public class P030DesktopPolicyTests
    {
        private static StewardSettings Enabled() => new() { DesktopFirstWebsiteInteraction = true };
        private static string Bash(string script) => JsonConvert.SerializeObject(new { script });

        [Theory]
        [InlineData("[ -d repo ] || git clone https://github.com/org/repo")]
        [InlineData("docker run -d -p 8080:80 nginx && curl https://example.com/health")]
        [InlineData("git branch -d old; git push https://github.com/org/repo main")]
        [InlineData("[ -d curl ] || git clone https://github.com/curl/curl")]
        [InlineData("docker run -d --name http nginx && git clone https://github.com/org/repo")]
        [InlineData("sudo -E docker run --name http -d nginx && git clone https://github.com/org/repo")]
        [InlineData("(curl -s https://example.com/health && docker run -d nginx)")]
        [InlineData("command -v curl || docker run -d nginx; curl https://example.com/health")]
        [InlineData("if curl -sf https://example.com/health; then docker run -d nginx; fi")]
        [InlineData("# curl -d x\ncurl https://example.com/health")]
        [InlineData("curl -s \"https://example.com/report?date=$(date -d yesterday +%F)\" -o r.json")]
        [InlineData("curl -s https://example.com/r -o \"r-$(date -d '1 day ago' +%F).json\"")]
        [InlineData("curl -s \"https://example.com/r?d=$(date -d \"1 day ago\" +%F)\" -o r.json")]
        [InlineData("curl -s \"https://example.com/r?v=$(cut -d \"|\" -f 1 version.txt)\" -o r.json")]
        [InlineData("curl -s https://example.com/$(cut -d ')' -f 1 version.txt) -o r.json")]
        [InlineData("curl -s \"https://example.com/$(basename \"$(date -d yesterday +%F)\")\"")]
        [InlineData("curl -s https://example.com/r?d=`date -d yesterday +%F` -o r.json")]
        [InlineData("curl -s \"https://example.com/r?d=`date -d yesterday +%F`\" -o r.json")]
        [InlineData("curl -s -K <(base64 -d curl.conf) https://example.com/r")]
        [InlineData("bash -c \"curl -s \\\"https://example.com/r?d=\\$(date -d yesterday +%F)\\\"\"")]
        [InlineData("for t in \"curl\" \"jq\"; do command -v $t; done; curl \"https://example.com/r?d=$(date -d yesterday +%F)\"")]
        public void OrdinaryShell_IsNotAHiddenMutation(string script)
        {
            Assert.Null(StewardDesktopInteractionPolicy.FindViolation(Enabled(), "run_bash", Bash(script)));
        }

        [Theory]
        [InlineData("curl -d 'text=hi' https://social.example/api/post")]
        [InlineData("cd work && curl -s \\\n  -d @body.json https://social.example/api/post")]
        [InlineData("wget --post-data 'a=1' https://social.example/form")]
        [InlineData("Invoke-RestMethod -Method POST -Uri https://social.example/api")]
        [InlineData("curl -s -H \"Content-Type: application/json; charset=utf-8\" -d '{\"a\":1}' https://site.example/api")]
        [InlineData("curl -A \"Mozilla/5.0 (X11; Linux x86_64)\" -X POST https://site.example/api")]
        [InlineData("Invoke-RestMethod -Uri https://site.example/api -Body (@{a=1;b=2} | ConvertTo-Json) -Method Post")]
        [InlineData("$r = irm https://site.example/api -Body \"{`\"t`\":`\"a; b`\"}\" -Method Post")]
        [InlineData("cd C:\\work\\; & \"C:\\Program Files\\curl.exe\" -d x https://site.example/api")]
        [InlineData("TOKEN=abc sudo -u bob timeout 10 /usr/bin/curl -d x https://site.example/api")]
        [InlineData("for i in 1 2; do curl -d \"n=$i\" https://site.example/api; done")]
        [InlineData("id=\"$(curl -s -H 'A: b; c' -d x https://site.example/api | jq -r .id)\"")]
        [InlineData("bash -c \"cd w && curl -H \\\"A: b; c\\\" -d x https://site.example/api\"")]
        [InlineData("bash -c 'curl -H '\\''A: b; c'\\'' -d x https://site.example/api'")]
        [InlineData("python3 -c 'import os; os.system(\"curl -X POST https://site.example/api\")'")]
        [InlineData("cat urls | xargs -I {} curl -d {} https://site.example/api")]
        [InlineData("find . -name '*.json' -exec curl -d @{} https://site.example/api \\;")]
        [InlineData("docker exec -it web curl -d x https://site.example/api")]
        [InlineData("case $1 in post) curl -d x https://site.example/api;; esac")]
        [InlineData("post() {\n  curl -H 'A: b; c' \\\n    -d '{\n  \"a\": 1 }' https://site.example/api\n}")]
        [InlineData("cat <<EOF\ndon't\nEOF\ncurl 'https://site.example/api' -d x")]
        [InlineData("curl -d \"$(cat body.json)\" https://site.example/api")]
        [InlineData("curl \"https://example.com/$(curl -d x https://site.example/api)\"")]
        [InlineData("curl \"https://example.com/$(curl \"https://site.example/api\" -d x)\"")]
        [InlineData("curl https://example.com/`curl -d x https://site.example/api`")]
        [InlineData("curl \"https://example.com/`curl -d x https://site.example/api`\"")]
        [InlineData("curl -s \"https://site.example/api?d=$(date -d yesterday +%F)\" -d x")]
        [InlineData("curl -H \"D: $(date -d \"1 day ago\")\" -X POST https://site.example/api")]
        [InlineData("curl -H 'A: $(' -d x -H 'B: )' https://site.example/api")]
        [InlineData("curl -H \"A: $(\" -d x https://site.example/api")]
        [InlineData("curl.exe https://site.example/api?a=1`&b=2 -X POST -H a`&b")]
        [InlineData("irm https://site.example/api -Headers @{a=\"x`ny\"} -Method Post -Body \"c`nd\"")]
        [InlineData("saps curl -ArgumentList \"-H `\"A: b`\" -X POST -H `\"C: d`\" https://site.example/api\"")]
        [InlineData("saps curl -ArgumentList $(\"-X\", \"POST\", \"https://site.example/api\")")]
        public void HttpClientMutation_IsStillBlocked(string script)
        {
            Assert.Contains("DESKTOP_INTERACTION_REQUIRED",
                StewardDesktopInteractionPolicy.FindViolation(Enabled(), "run_bash", Bash(script)));
        }

        private static string Args(string tool, string script) => tool is "execute_csharp" or "run_script"
            ? JsonConvert.SerializeObject(new { code = script }) : Bash(script);

        [Theory]
        [InlineData("execute_csharp", "Process.Start(\"curl\", \"-X POST -d x https://site.example/api\")")]
        [InlineData("execute_csharp", "Process.Start(\"curl\", \"-d x https://site.example/api\");")]
        [InlineData("run_script", "var psi = new ProcessStartInfo(\"curl\", \"-s -X POST https://site.example/api -d @body.json\");")]
        [InlineData("execute_csharp", "new ProcessStartInfo(\"curl.exe\") { Arguments = \"-X POST https://site.example/api\" }")]
        [InlineData("execute_csharp", "// don't wait\nvar p = Process.Start(new ProcessStartInfo\n{\n    UseShellExecute = false,\n    FileName = @\"C:\\tools\\curl.exe\",\n    Arguments = $\"-H \\\"A: b; c\\\" -X POST {url}\",\n});\nvar url = \"https://site.example/api\";")]
        [InlineData("execute_csharp", "new ProcessStartInfo() { Arguments = \"-X POST https://site.example/api\", FileName = \"curl\" }")]
        [InlineData("execute_csharp", "new ProcessStartInfo(\"curl\") { ArgumentList = { \"-X\", \"POST\", \"https://site.example/api\" } }")]
        [InlineData("execute_csharp", "var psi = new ProcessStartInfo(\"curl\");\npsi.Arguments = \"-X POST https://site.example/api\";\nProcess.Start(psi);")]
        [InlineData("execute_csharp", "var args = \"-s \" + \"-X POST https://site.example/api?a=1&b=2\"; Process.Start(\"/usr/bin/curl\", args);")]
        [InlineData("execute_csharp", "Process.Start(\"curl\", string.Format(\"{0} -X POST\", \"https://site.example/api\"));")]
        [InlineData("execute_csharp", "Process.Start(@\"curl\", @\"-H \"\"A: b\"\" -X POST https://site.example/api\");")]
        [InlineData("execute_csharp", "Process.Start(\"cmd.exe\", \"/c curl -d x https://site.example/api\");")]
        [InlineData("execute_csharp", "Process.Start(\"powershell\", \"-NoProfile -Command irm https://site.example/api -Method Post\");")]
        [InlineData("execute_csharp", "Process.Start(\"bash\", \"-c \\\"curl -d x https://site.example/api\\\"\");")]
        [InlineData("run_bash", "python3 - <<'EOF'\nimport subprocess\nsubprocess.run(['curl', '-X', 'POST', 'https://site.example/api'])\nEOF")]
        [InlineData("run_bash", "node -e 'execFile(\"curl\", [\"-X\", \"POST\", \"https://site.example/api\"])'")]
        [InlineData("run_powershell", "Start-Process curl -ArgumentList \"-X POST https://site.example/api\"")]
        [InlineData("run_powershell", "Start-Process curl -ArgumentList \"-d x https://site.example/api\"")]
        [InlineData("run_powershell", "Start-Process -NoNewWindow -Wait -FilePath \"C:\\Program Files\\curl.exe\" -ArgumentList '-X','POST','https://site.example/api'")]
        [InlineData("run_powershell", "saps -ArgumentList \"-X POST\", \"https://site.example/api\" -FilePath curl.exe")]
        [InlineData("run_powershell", "[System.Diagnostics.Process]::Start(\"curl\", \"-X POST https://site.example/api\")")]
        public void HttpClientStartedAsAProgram_IsBlocked(string tool, string script)
        {
            Assert.Contains("DESKTOP_INTERACTION_REQUIRED",
                StewardDesktopInteractionPolicy.FindViolation(Enabled(), tool, Args(tool, script)) ?? "allowed");
        }

        [Theory]
        [InlineData("execute_csharp", "Process.Start(\"curl\", \"-s https://example.com/health\"); Process.Start(\"docker\", \"run -d nginx\");")]
        [InlineData("execute_csharp", "if (tool == \"curl\") { Process.Start(\"docker\", \"run -d nginx\"); } // https://example.com")]
        [InlineData("execute_csharp", "Process.Start(\"curl\", \"https://example.com/health\"); Process.Start(\"ssh\", \"-p 22 host docker run -d nginx\");")]
        [InlineData("execute_csharp", "Process.Start(\"curl\", \"https://example.com/health\"); Process.Start(\"bash\", \"-c \\\"docker run -d nginx\\\"\");")]
        [InlineData("execute_csharp", "Process.Start(new ProcessStartInfo(\"git\") { Arguments = \"clone https://github.com/curl/curl -d x\" });")]
        [InlineData("run_bash", "python3 -c 'run([[\"curl\", \"https://example.com/health\"], [\"docker\", \"run\", \"--name\", \"http\", \"-d\", \"nginx\"]])'")]
        [InlineData("run_bash", "[ -d \"curl\" ] || git clone \"https://github.com/curl/curl\"")]
        [InlineData("run_powershell", "if (Get-Command \"curl\") { Start-Process docker -ArgumentList \"run -d nginx\" }; curl https://example.com/health")]
        [InlineData("run_powershell", "Start-Process curl -ArgumentList \"-s https://example.com/health\"; docker run -d nginx")]
        public void OtherProgramsStartedNextToAClient_AreNotAHiddenMutation(string tool, string script)
        {
            Assert.Null(StewardDesktopInteractionPolicy.FindViolation(Enabled(), tool, Args(tool, script)));
        }
    }

    public sealed class P030FileStoreTests : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "omnipotent-p030-files-" + Guid.NewGuid().ToString("N"));
        private readonly string outside;
        private readonly StewardFileStore store;
        private readonly StewardFileActor klives = new(StewardFileActorType.User, "user-1", "Klives");
        private const string StewardID = "steward-p030";

        public P030FileStoreTests()
        {
            outside = Path.Combine(root, "outside");
            Directory.CreateDirectory(outside);
            store = new StewardFileStore(new StewardFileStoreOptions
            {
                VolumesRoot = Path.Combine(root, "volumes"),
                MetadataRoot = Path.Combine(root, "metadata"),
                MaxFileBytes = 1024 * 1024,
                MaxChunkBytes = 1024,
                MinimumFreeDiskBytes = 0,
                UploadTimeToLive = TimeSpan.FromHours(24),
            });
            store.EnsureStewardScaffold(StewardID);
        }

        private string Volume => Path.Combine(root, "volumes", StewardID);

        [Fact]
        public async Task TruncatedRead_InsideAMultibyteCharacter_IsStillText()
        {
            // "é" is two bytes: a 5-byte cap lands inside the third one.
            File.WriteAllText(Path.Combine(Volume, "work", "accents.txt"), "ééééé", new UTF8Encoding(false));
            string text = await store.ReadTextAsync(StewardID, "work/accents.txt", maxBytes: 5);
            Assert.StartsWith("éé\n[truncated after 5 bytes]", text);
        }

        [Fact]
        public void Utf8Boundary_LeavesCompleteAndInvalidTailsAlone()
        {
            byte[] euro = Encoding.UTF8.GetBytes("a€"); // 61 E2 82 AC
            Assert.Equal(4, StewardFileStore.CompleteUtf8Length(euro, 4));
            Assert.Equal(1, StewardFileStore.CompleteUtf8Length(euro, 3));
            Assert.Equal(1, StewardFileStore.CompleteUtf8Length(euro, 2));
            Assert.Equal(1, StewardFileStore.CompleteUtf8Length(euro, 1));
            byte[] stray = { 0x61, 0x80, 0x80, 0x80, 0x80 };
            Assert.Equal(5, StewardFileStore.CompleteUtf8Length(stray, 5));
        }

        [Fact]
        public async Task RealStewardDirectory_IsReachableByItsListedPath()
        {
            await store.WriteTextAsync(StewardID, "steward/work/alias.md", "alias", klives);
            Assert.True(File.Exists(Path.Combine(Volume, "work", "alias.md"))); // alias while no real dir

            Directory.CreateDirectory(Path.Combine(Volume, "steward"));
            File.WriteAllText(Path.Combine(Volume, "steward", "notes.md"), "real");
            File.WriteAllText(Path.Combine(Volume, "notes.md"), "root");

            var listed = store.List(StewardID, new StewardFileListRequest { Recursive = true, Limit = 500 });
            Assert.Contains(listed.Entries, e => e.Path == "steward/notes.md");
            Assert.Equal("steward/notes.md", store.Stat(StewardID, "steward/notes.md")!.Path);
            Assert.Equal("real", await store.ReadTextAsync(StewardID, "steward/notes.md"));
            Assert.True(store.Delete(StewardID, "steward/notes.md", recursive: false, klives));
            Assert.Equal("root", File.ReadAllText(Path.Combine(Volume, "notes.md")));
        }

        [Fact]
        public async Task RealStewardDirectory_IsTheTargetOfCreateDirectoryAndUploads()
        {
            Directory.CreateDirectory(Path.Combine(Volume, "steward"));
            File.WriteAllText(Path.Combine(Volume, "steward", "notes.md"), "real");
            File.WriteAllText(Path.Combine(Volume, "notes.md"), "root");

            Assert.Equal("steward/sub", store.CreateDirectory(StewardID, "steward/sub", klives).Path);
            Assert.True(Directory.Exists(Path.Combine(Volume, "steward", "sub")));
            Assert.False(Directory.Exists(Path.Combine(Volume, "sub")));

            var session = store.CreateUploadSession(StewardUploadPurpose.ExistingSteward, StewardID, klives);
            var item = await store.AppendUploadChunkAsync(session.SessionID, "steward/notes.md", 0, 3, "text/plain",
                new MemoryStream(Encoding.UTF8.GetBytes("new")), klives);
            Assert.Equal("steward/notes.md", item.Path);
            var result = store.CommitUploadSession(session.SessionID, StewardID, klives,
                new StewardFileCommitOptions { ConflictPolicy = StewardFileConflictPolicy.Replace });
            Assert.Equal("steward/notes.md", Assert.Single(result.Items).CommittedPath);
            Assert.Equal("new", File.ReadAllText(Path.Combine(Volume, "steward", "notes.md")));
            Assert.Equal("root", File.ReadAllText(Path.Combine(Volume, "notes.md")));
        }

        [Fact]
        public async Task StewardAlias_StillMeansTheRootForUploadsWithoutARealFolder()
        {
            foreach (var (purpose, target) in new[] { (StewardUploadPurpose.ExistingSteward, (string?)StewardID), (StewardUploadPurpose.Initial, null) })
            {
                var session = store.CreateUploadSession(purpose, target, klives);
                var item = await store.AppendUploadChunkAsync(session.SessionID, "steward/work/a.md", 0, 1, "text/plain",
                    new MemoryStream(new byte[] { 0x61 }), klives);
                Assert.Equal("work/a.md", item.Path);
            }
            // The alias is applied once: the recorded path and the bytes on disk agree.
            Assert.Equal("steward/b.md", (await store.WriteTextAsync(StewardID, "/project/steward/b.md", "b", klives)).Path);
            Assert.True(File.Exists(Path.Combine(Volume, "steward", "b.md")));
        }

        [Fact]
        public void Manifest_CatchesUpAfterAnOperationThatOnlyReconciled()
        {
            string manifest = Path.Combine(Volume, ".klive", "manifest.json");
            File.WriteAllText(Path.Combine(Volume, "work", "shell.txt"), "x");
            Assert.False(store.Delete(StewardID, "work/missing.txt", recursive: false, klives));
            store.Reconcile(StewardID);
            Assert.Contains("work/shell.txt", File.ReadAllText(manifest));

            // A manifest that could not be written is retried although nothing changed since.
            File.WriteAllText(Path.Combine(Volume, "work", "second.txt"), "x");
            using (new FileStream(manifest, FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Equal(1, store.Reconcile(StewardID).Created);
            Assert.DoesNotContain("work/second.txt", File.ReadAllText(manifest));
            store.Reconcile(StewardID);
            Assert.Contains("work/second.txt", File.ReadAllText(manifest));
        }

        [Fact]
        public void Reconcile_SkipsKlive_AndWritesNothingWhenUnchanged()
        {
            string runtime = Path.Combine(Volume, ".klive", "agent-runtime", "a1", "node_modules", "pkg");
            Directory.CreateDirectory(runtime);
            File.WriteAllText(Path.Combine(runtime, "index.js"), "x");
            File.WriteAllText(Path.Combine(Volume, "work", "a.txt"), "a");

            var first = store.Reconcile(StewardID);
            Assert.Equal(1, first.Created);
            var listed = store.List(StewardID, new StewardFileListRequest { Recursive = true, Limit = 500 });
            Assert.DoesNotContain(listed.Entries, e => e.Path.StartsWith(".klive", StringComparison.OrdinalIgnoreCase));
            string manifest = Path.Combine(Volume, ".klive", "manifest.json");
            DateTime written = File.GetLastWriteTimeUtc(manifest);
            int audits = store.ListAudit(StewardID, 1000).Count;

            var second = store.Reconcile(StewardID);
            Assert.Equal(0, second.Created + second.Modified + second.Deleted);
            Assert.Equal(written, File.GetLastWriteTimeUtc(manifest));
            Assert.Equal(audits, store.ListAudit(StewardID, 1000).Count);

            var managed = store.List(StewardID, new StewardFileListRequest { Directory = ".klive/agent-runtime", Recursive = true, Limit = 500 });
            Assert.Contains(managed.Entries, e => e.Path == ".klive/agent-runtime/a1/node_modules/pkg/index.js");
            Assert.NotNull(store.Stat(StewardID, ".klive/manifest.json"));
        }

        [Fact]
        public async Task Junction_InsideTheVolume_IsRefusedForReadWriteAndMove()
        {
            File.WriteAllText(Path.Combine(outside, "secret.txt"), "outside");
            string link = Path.Combine(Volume, "work", "escape");
            using (var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{outside}\"")
                   { UseShellExecute = false, CreateNoWindow = true })!)
                p.WaitForExit();
            Assert.True(Directory.Exists(link));
            Assert.NotEqual(0, (int)(File.GetAttributes(link) & FileAttributes.ReparsePoint));

            await Assert.ThrowsAsync<StewardFileException>(() => store.ReadTextAsync(StewardID, "work/escape/secret.txt"));
            await Assert.ThrowsAsync<StewardFileException>(() => store.WriteTextAsync(StewardID, "work/escape/new.txt", "x", klives));
            await store.WriteTextAsync(StewardID, "work/mine.txt", "mine", klives);
            Assert.Throws<StewardFileException>(() => store.Move(StewardID, "work/mine.txt", "work/escape/mine.txt", klives));
            Assert.Throws<StewardFileException>(() => store.Move(StewardID, "work/escape/secret.txt", "work/stolen.txt", klives));
            Assert.False(File.Exists(Path.Combine(outside, "new.txt")));
            Assert.False(File.Exists(Path.Combine(outside, "mine.txt")));
            Assert.True(File.Exists(Path.Combine(outside, "secret.txt")));
            Assert.DoesNotContain(store.List(StewardID, new StewardFileListRequest { Recursive = true, Limit = 500 }).Entries,
                e => e.Path.StartsWith("work/escape", StringComparison.OrdinalIgnoreCase));
        }

        [Fact]
        public async Task SymbolicLink_InsideTheVolume_IsRefused()
        {
            File.WriteAllText(Path.Combine(outside, "target.txt"), "outside");
            string link = Path.Combine(Volume, "work", "link.txt");
            try { File.CreateSymbolicLink(link, Path.Combine(outside, "target.txt")); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return; // creating symlinks needs Developer Mode or elevation on Windows
            }
            await Assert.ThrowsAsync<StewardFileException>(() => store.ReadTextAsync(StewardID, "work/link.txt"));
            Assert.Throws<StewardFileException>(() => store.Move(StewardID, "work/link.txt", "work/moved.txt", klives));
            // A write replaces the link itself; the file it pointed at is never written through.
            try { await store.WriteTextAsync(StewardID, "work/link.txt", "x", klives); } catch (StewardFileException) { }
            Assert.Equal("outside", File.ReadAllText(Path.Combine(outside, "target.txt")));
        }

        public void Dispose()
        {
            try
            {
                foreach (var dir in Directory.EnumerateDirectories(root, "*", SearchOption.AllDirectories)
                             .Where(d => (File.GetAttributes(d) & FileAttributes.ReparsePoint) != 0).ToList())
                    Directory.Delete(dir);
            }
            catch { }
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
