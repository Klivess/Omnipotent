using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Omnipotent.Services.Demiurge;
using Omnipotent.Services.Demiurge.Containers;
using Xunit.Abstractions;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>
    /// More agents than computers on this machine's Docker, through the code Demiurge itself uses. Opt-in: set
    /// DEMIURGE_SHARE_COMPUTERS=1. The first run builds the desktop image. Its computers are removed at the end.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public class ComputerSharingOnDocker(ITestOutputHelper output)
    {
        private const string Page = "http://127.0.0.1:8123/form.html";
        private readonly ConcurrentQueue<string> log = new();
        private readonly Stopwatch clock = Stopwatch.StartNew();
        private void Say(string text) => log.Enqueue($"{clock.Elapsed.TotalSeconds,7:0.0}  {text}");

        private static bool Off => Environment.GetEnvironmentVariable("DEMIURGE_SHARE_COMPUTERS") != "1";

        private ContainerDesktopManager Manager(string dir, ComputerSlots.Times times, long memory)
        {
            var registry = new ContainerRegistry(Say, Path.Combine(dir, "containers.json"));
            var orchestrator = new ContainerOrchestrator(registry, Say, _ => Image, StewardContainerConfig.ResolveDockerUri(), "127.0.0.1");
            return new ContainerDesktopManager(registry, orchestrator, times: times, log: Say)
            {
                MemoryForSlots = memory, Usage = new ComputerUsage(null), SlotWait = TimeSpan.FromSeconds(20), SlotPoll = TimeSpan.FromSeconds(1),
            };
        }

        /// <summary>DEMIURGE_SHARE_IMAGE names an image made from this build; otherwise the usual one is brought up to date.</summary>
        private static string Image => Environment.GetEnvironmentVariable("DEMIURGE_SHARE_IMAGE") ?? StewardSettings.Defaults.DesktopImage;

        private static long MemoryFor(int slots) => 1024L * 1024 * 1024 + slots * DesktopCapacityPolicy.DesktopMemoryLimitBytes + 1024;

        private async Task<string> Run(ContainerDesktopManager manager, Steward steward, string agent, string tool, object args, CancellationToken ct, bool mustWork = true)
        {
            var adapter = await manager.GetAdapterForAgentAsync(steward, agent, requireVisualReady: false, ct: ct);
            var result = await adapter.ExecuteAsync(tool, JsonSerializer.Serialize(args), ct);
            if (mustWork) Assert.True(result.Success, $"{agent} {tool}: {result.Text}");
            return result.Text ?? "";
        }

        /// <summary>A page to work on, served from inside the computer by a program its start-up script brings back.</summary>
        private const string Setup = """
            mkdir -p /agent-runtime/site && cd /agent-runtime/site
            cat > form.html <<'H'
            <title>Form</title><label>Name <input id=name aria-label=Name></label><button onclick="document.title='Saved '+document.getElementById('name').value">Save</button>
            <p id=c></p><script>if(!document.cookie.includes('login='))document.cookie='login='+Date.now()+'; max-age=99999';
            if(!document.cookie.includes('visit='))document.cookie='visit='+Date.now();document.getElementById('c').textContent=document.cookie;
            if(location.search.includes('ask'))addEventListener('beforeunload',e=>{e.preventDefault();e.returnValue='x'})</script>
            H
            cat > /agent-runtime/on-start.sh <<'H'
            cd /agent-runtime/site && nohup python3 -m http.server 8123 --bind 127.0.0.1 >/tmp/site.log 2>&1 &
            echo "started $(date +%T.%N) by $(ps -o args= -p $PPID)" >> /agent-runtime/starts
            H
            bash /agent-runtime/on-start.sh
            for i in $(seq 40); do curl -s -o /dev/null http://127.0.0.1:8123/form.html && break; sleep 0.5; done
            curl -sS -o /dev/null -w 'HTTP %{http_code}' http://127.0.0.1:8123/form.html || cat /tmp/site.log
            """;

        [Fact]
        public async Task ASleepingComputerComesBackWithItsPagesCookiesAndStartUpScript()
        {
            if (Off) return;
            string dir = Directory.CreateTempSubdirectory("sharing-docker").FullName;
            var manager = Manager(dir, ComputerSlots.Usual, MemoryFor(2));
            var steward = new Steward { StewardID = "sleep-" + Guid.NewGuid().ToString("N")[..8], Name = "Sleep test" };
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(12));
            try
            {
                Assert.Null(await manager.TryBootstrapAsync(Image, limit.Token));
                string served = await Run(manager, steward, "a", "computer_terminal", new { command = Setup.ReplaceLineEndings("\n") }, limit.Token);
                Say("page served: " + served);
                Assert.Contains("HTTP 200", served);
                foreach (string url in new[] { Page, Page + "?two", Page + "?ask" })
                    await Run(manager, steward, "a", "computer_navigate", new { url, newTab = true }, limit.Token);
                Say(await Run(manager, steward, "a", "computer_browser_inspect", new { mode = "tabs" }, limit.Token));
                Say("typed: " + await Run(manager, steward, "a", "computer_browser_action", new { op = "fill", css = "#name", value = "half done" }, limit.Token));
                string Cookies(string page) => string.Join("; ", System.Text.RegularExpressions.Regex.Matches(page, @"(login|visit)=\d+").Select(m => m.Value).Distinct().Order());
                string before = Cookies(await Run(manager, steward, "a", "computer_browser_inspect", new { mode = "dom" }, limit.Token));

                var record = manager.Registry.ForSteward(steward.StewardID).Single();
                // The first start may have run the script too: it was written while the computer still came up.
                await Run(manager, steward, "a", "computer_terminal", new { command = "rm /agent-runtime/starts" }, limit.Token);
                var stopping = Stopwatch.StartNew();
                await manager.SleepForTests(record, "someone else needed it", limit.Token);
                Say($"asleep after {stopping.Elapsed.TotalSeconds:0.0} s");
                stopping.Restart();
                await Run(manager, steward, "a", "computer_terminal", new { command = "true" }, limit.Token);
                Say($"woken after {stopping.Elapsed.TotalSeconds:0.0} s");
                Say("notes: " + manager.TakeNotes(record.ContainerID));
                string tabs = "";
                for (int i = 0; i < 40 && !(tabs.Contains("?two") && tabs.Contains("?ask")); i++)
                {
                    await Task.Delay(1500, limit.Token);
                    tabs = await Run(manager, steward, "a", "computer_browser_inspect", new { mode = "tabs" }, limit.Token, mustWork: false);
                }
                Say($"pages back after {stopping.Elapsed.TotalSeconds:0.0} s: {tabs}");
                string starts = await Run(manager, steward, "a", "computer_terminal", new { command = "cat /agent-runtime/starts; cat /tmp/on-start.log" }, limit.Token);
                Say("start-up script: " + starts);
                // On a busy machine a tab is there well before its page. A page that lost its cookies writes new ones, with another time.
                string page = "";
                for (int i = 0; i < 40 && Cookies(page) == ""; i++)
                {
                    if (i > 0) await Task.Delay(1500, limit.Token);
                    page = await Run(manager, steward, "a", "computer_browser_inspect", new { mode = "dom" }, limit.Token, mustWork: false);
                }
                Say($"page after {stopping.Elapsed.TotalSeconds:0.0} s: {page}");
                Say($"cookies before: {before}; after: {Cookies(page)}");
                Assert.Contains("visit=", before);
                Assert.Equal(before, Cookies(page));
                Assert.Contains("?two", tabs);
                Assert.Contains("?ask", tabs);
                Assert.Single(starts.Split('\n'), line => line.StartsWith("started "));
            }
            finally { await CleanUp(manager, steward, dir); }
        }

        private const string FormPage = """
            mkdir -p /agent-runtime/site && cd /agent-runtime/site && head -c 300000 /dev/urandom > report.bin
            cat > sign.html <<'H'
            <title>Sign up</title><h1>Sign up</h1><form onsubmit="return false">
            <label>First name <input name=first></label><label for=e>Email</label><input id=e type=email>
            <label>Country <select name=country><option value="">Choose</option><option value=fr>France</option><option value=uk>United Kingdom</option></select></label>
            <div role=combobox tabindex=0 aria-label="Topic" aria-haspopup=listbox aria-expanded=false id=topic>Pick one</div>
            <ul role=listbox id=list hidden><li role=option>Music</li><li role=option>Cooking</li><li role=option>Travel</li></ul>
            <label><input type=checkbox name=terms> I agree</label>
            <fieldset><legend>Plan</legend><label><input type=radio name=plan value=free> Free</label><label><input type=radio name=plan value=pro> Pro</label></fieldset>
            <label>About <textarea name=about></textarea></label><label>Born <input type=date name=born></label></form>
            <a href=report.bin download>Download report</a>
            <script>const t=document.getElementById('topic'),l=document.getElementById('list');
            t.onclick=()=>setTimeout(()=>{l.hidden=!l.hidden;t.setAttribute('aria-expanded',!l.hidden)},150);
            l.onclick=e=>{t.textContent=e.target.textContent;l.hidden=true;t.setAttribute('aria-expanded',false)}</script>
            H
            (setsid nohup python3 -m http.server 8123 --bind 127.0.0.1 >/tmp/site.log 2>&1 &)
            for i in $(seq 40); do curl -s -o /dev/null http://127.0.0.1:8123/sign.html && break; sleep 0.5; done
            curl -sS -o /dev/null -w 'HTTP %{http_code}' http://127.0.0.1:8123/sign.html
            """;

        [Fact]
        public async Task FormsDownloadsBackgroundCommandsAndPdfsWorkInARealComputer()
        {
            if (Off) return;
            string dir = Directory.CreateTempSubdirectory("sharing-docker").FullName;
            var manager = Manager(dir, ComputerSlots.Usual, MemoryFor(2));
            var steward = new Steward { StewardID = "tools-" + Guid.NewGuid().ToString("N")[..8], Name = "Tools test" };
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(6));
            var ended = new TaskCompletionSource<string>();
            var jobs = new StewardBackgroundJobs(Path.Combine(dir, "jobs"), job => { ended.TrySetResult(job.Report ?? ""); return Task.CompletedTask; }, Say);
            var wrong = new List<string>();
            void Check(bool right, string what) { Say((right ? "OK    " : "WRONG ") + what); if (!right) wrong.Add(what); }
            Task<string> Browser(object args) => Run(manager, steward, "a", "computer_browser_action", args, limit.Token, mustWork: false);
            Task<string> Shell(string command) => Run(manager, steward, "a", "computer_terminal", new { command = command.ReplaceLineEndings("\n") }, limit.Token, mustWork: false);
            try
            {
                Assert.Null(await manager.TryBootstrapAsync(Image, limit.Token));
                Check((await Shell(FormPage)).Contains("HTTP 200"), "the page is served");

                // A command left running, while the browser is used.
                var record = manager.Registry.ForSteward(steward.StewardID).Single();
                string segment = StewardAgentRuntime.Segment(steward.DesktopAllocation, "a");
                var (job, launch) = jobs.PrepareInComputer(steward.StewardID, "a", segment, record.ContainerID, "for i in $(seq 12); do echo step $i; sleep 1; done; exit 3", null, 300);
                var since = Stopwatch.StartNew();
                string launched = await Shell(launch);
                Check(launched.Contains(StewardBackgroundJobs.StartedMarker) && since.Elapsed < TimeSpan.FromSeconds(9), $"a background command answers at once ({since.Elapsed.TotalSeconds:0.0} s)");
                jobs.StartedInComputer(job);
                Check(ComputerBackgroundJobs.IsRunning(record.ContainerID), "its computer counts as at work");

                await Run(manager, steward, "a", "computer_navigate", new { url = "http://127.0.0.1:8123/sign.html", newTab = true }, limit.Token);
                string filled = await Browser(new { op = "fill_form", fields = new object[]
                {
                    new { label = "First name", value = "Ann" }, new { label = "Email", value = "ann@example.com" }, new { label = "Country", value = "United Kingdom" },
                    new { label = "Topic", value = "Cooking" }, new { label = "I agree", @checked = true }, new { label = "Pro", @checked = true },
                    new { label = "About", value = "Two\nlines" }, new { label = "Born", value = "1990-05-17" }, new { label = "Shoe size", value = "43" },
                } });
                Say("fill_form: " + filled);
                string values = await Run(manager, steward, "a", "computer_cdp", new { action = "evaluate", expression = "Promise.resolve([...document.querySelectorAll('input,select,textarea')].map(x=>x.type=='checkbox'||x.type=='radio'?x.checked:x.value).concat(document.getElementById('topic').textContent).join('|'))" }, limit.Token, mustWork: false);
                Say("values: " + values);
                foreach (string expected in new[] { "Ann", "ann@example.com", "uk", "Cooking", "1990-05-17", "Two" }) Check(values.Contains(expected), "the form holds " + expected);
                Check(values.Contains("|uk|true|false|true|"), "the box and the right plan are ticked");
                Check(filled.Contains("Shoe size"), "the field that does not exist is named");

                string saved = await Browser(new { op = "download", text = "Download report" });
                Say("download: " + saved);
                Check(saved.Contains("/project/downloads/"), "a download says where it is");
                Check((await Shell("find /project/downloads -type f -size +290k | wc -l")).Contains("\n1"), "the file is there, whole");

                await Shell("mkdir -p /agent-runtime/print/x; echo '<h1>Hello PDF</h1>' > /agent-runtime/print/x/page.html");
                string tabsBefore = await Run(manager, steward, "a", "computer_browser_inspect", new { mode = "tabs" }, limit.Token);
                string printed = await Shell(StewardDocumentPrinter.PrintCommand("/agent-runtime/print/x", "file:///agent-runtime/print/x/page.html"));
                Check(printed.Contains(StewardDocumentPrinter.ReadyMarker), "a page is printed: " + printed);
                Check((await Shell("head -c 5 /agent-runtime/print/x/out.pdf")).Contains("%PDF-"), "it is a PDF");
                Check(tabsBefore == await Run(manager, steward, "a", "computer_browser_inspect", new { mode = "tabs" }, limit.Token), "the visible browser was left alone");

                var done = await ended.Task.WaitAsync(TimeSpan.FromSeconds(60), limit.Token);
                Say("job report: " + done);
                Check(done.Contains("step 12") && done.Contains("3"), "the end of the command comes with its output and exit code");
                Check(!ComputerBackgroundJobs.IsRunning(record.ContainerID), "its computer is free again");
                Assert.True(wrong.Count == 0, string.Join("; ", wrong));
            }
            finally { jobs.Dispose(); await CleanUp(manager, steward, dir); }
        }

        /// <summary>Five agents and two computers. Each works in periods: a few actions with thinking in between, then an
        /// end, and again. A period is longer than a turn, so computers change hands inside one as well. None may lose its
        /// computer there unless it was told first.</summary>
        [Fact]
        public async Task FiveAgentsShareTwoComputers_AndNoneLosesItsOwnMidTask()
        {
            if (Off) return;
            const int agents = 5, slots = 2, periods = 2, actions = 6;
            string dir = Directory.CreateTempSubdirectory("sharing-docker").FullName;
            var manager = Manager(dir, new ComputerSlots.Times
            {
                TurnLength = TimeSpan.FromSeconds(25), Notice = TimeSpan.FromSeconds(8), QuietMoment = TimeSpan.FromSeconds(3),
                QuietMomentWithin = TimeSpan.FromSeconds(40), AfterTurn = TimeSpan.FromSeconds(4), UnusedWhileOthersWait = TimeSpan.FromSeconds(45), OfferLasts = TimeSpan.FromSeconds(40),
            }, MemoryFor(slots));
            var steward = new Steward { StewardID = "share-" + Guid.NewGuid().ToString("N")[..8], Name = "Sharing test" };
            var ready = new ConcurrentDictionary<string, SemaphoreSlim>();
            var warned = new ConcurrentDictionary<string, bool>();
            var sentAway = new ConcurrentDictionary<string, int>();
            manager.CallAgent = (_, agent, _) => ready.GetOrAdd(agent, _ => new(0)).Release();
            manager.TellAgent = (_, agent, text) => { warned[agent] = true; Say($"told {agent}: {text}"); return true; };
            using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(14));
            int most = 0, unwarned = 0;
            using var watching = CancellationTokenSource.CreateLinkedTokenSource(limit.Token);
            var watcher = Task.Run(async () =>
            {
                while (!watching.IsCancellationRequested)
                {
                    int running = manager.Registry.ForSteward(steward.StewardID).Count(r => !r.Suspended && !r.Lost);
                    if (running > most) most = running;
                    try { await Task.Delay(500, watching.Token); } catch (OperationCanceledException) { }
                }
            });

            async Task Agent(int n)
            {
                string agent = "a" + n;
                for (int period = 0; period < periods; period++)
                {
                    string? boot = null;
                    warned[agent] = false;
                    for (int action = 0; action < actions; action++)
                    {
                        string said;
                        while (true)
                            try
                            {
                                said = await Run(manager, steward, agent, "computer_terminal",
                                    new { command = $"mkdir -p /agent-runtime/w; echo {period}.{action} >> /agent-runtime/w/done; sleep 2; stat -c %Y /proc/1; echo ok" }, limit.Token);
                                break;
                            }
                            catch (DesktopCapacityException ex)
                            {
                                sentAway.AddOrUpdate(agent, 1, (_, c) => c + 1);
                                Say($"{agent} was sent away: {ex.Message}");
                                await ready.GetOrAdd(agent, _ => new(0)).WaitAsync(TimeSpan.FromMinutes(3), limit.Token);
                            }
                        string now = manager.Registry.ForSteward(steward.StewardID).Single(r => r.AgentID == agent).ContainerID + "/" + said.Split('\n').FirstOrDefault(l => long.TryParse(l.Trim(), out _));
                        if (boot != null && boot != now && !warned[agent]) { Interlocked.Increment(ref unwarned); Say($"!!! {agent} lost its computer without a word in period {period}, action {action}"); }
                        boot = now;
                        string note = manager.TakeNotes(now.Split('/')[0]);
                        if (note.Length > 0) Say($"{agent} read: {note}");
                        await Task.Delay(TimeSpan.FromSeconds(4 + (n + action) % 3 * 3), limit.Token); // the model thinks
                    }
                    Say($"{agent} finished period {period}");
                    manager.AgentTurnEnded(steward.StewardID, agent);
                    await Task.Delay(TimeSpan.FromSeconds(6), limit.Token);
                }
            }

            try
            {
                Assert.Null(await manager.TryBootstrapAsync(Image, limit.Token));
                await Task.WhenAll(Enumerable.Range(0, agents).Select(n => Task.Run(() => Agent(n))));
                var day = manager.Usage!.Days(1).SingleOrDefault() ?? new ComputerUsage.Day();
                Say($"RESULT most at once {most} of {slots}; waited {day.Waited} (average {(day.Waited == 0 ? 0 : day.WaitedSeconds / day.Waited):0} s); places in line {day.WaitedInVain}; "
                    + $"handed over after a warning {day.HandedOver}; stopped mid-work {day.StoppedMidWork}; lost without a word {unwarned}; sent away {string.Join(", ", sentAway.Select(x => x.Key + " " + x.Value))}");
                Assert.Equal(0, day.StoppedMidWork);
                Assert.Equal(0, unwarned);
                Assert.True(day.HandedOver > 0, "no turn ran out, so this did not try the hard part");
                Assert.True(most <= slots, $"{most} computers ran at once");
            }
            finally { watching.Cancel(); await watcher; await CleanUp(manager, steward, dir); }
        }

        private async Task CleanUp(ContainerDesktopManager manager, Steward steward, string dir)
        {
            foreach (var record in manager.Registry.ForSteward(steward.StewardID).ToList())
                try { await manager.Orchestrator.StopContainerAsync(record.ContainerID, CancellationToken.None); }
                catch (Exception ex) { Say($"Could not remove a test computer: {ex.Message}"); }
            foreach (string line in log) output.WriteLine(line);
            try { Directory.Delete(dir, true); } catch (IOException) { }
        }
    }
}
