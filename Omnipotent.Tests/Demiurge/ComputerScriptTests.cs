using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>The scripts that run inside a computer, run here with made-up programs in place of its own.</summary>
    public sealed class ComputerScriptTests
    {
        private static async Task<(int ExitCode, string Output)> RunAsync(string script)
        {
            string file = Path.Combine(Path.GetTempPath(), "computer-script-" + Guid.NewGuid().ToString("N") + ".sh");
            await File.WriteAllTextAsync(file, ContainerOrchestrator.NormalizeLinuxShellScript(script));
            try { return await ContainerDependencyBootstrapper.RunProcessAsync(BashTheoryAttribute.Bash, new[] { file.Replace('\\', '/') }, TimeSpan.FromSeconds(30), CancellationToken.None); }
            finally { File.Delete(file); }
        }

        // A browser that had exited stayed in the process table, and every later one was refused.
        [BashTheory]
        [InlineData("", false)]
        [InlineData("Z\\nZl\\n", false)]
        [InlineData("Z\\nD\\n", true)] // waiting on the disk: it still holds the profile
        [InlineData("Ssl\\nZ\\n", true)]
        public async Task OnlyABrowserThatHasNotEndedCountsAsRunning(string states, bool runs)
        {
            string ps = $"ps() {{ printf '{states}'; }}\n";
            string functions = string.Join('\n', ContainerOrchestrator.BrowserLaunchScriptForExec.Split('\n').Where(l => l.StartsWith("chromium_")));
            Assert.Equal(runs ? 0 : 1, (await RunAsync(ps + ContainerOrchestrator.ChromiumAlive)).ExitCode);
            Assert.Equal(runs ? 0 : 1, (await RunAsync(ps + functions + "\nchromium_alive")).ExitCode);
        }

        // Every program the launch script starts, except those that decide the outcome here.
        private const string Computer = """
            export OMNIPOTENT_BROWSER_PROFILE="$(mktemp -d)"
            trap 'rm -rf "$OMNIPOTENT_BROWSER_PROFILE"' EXIT
            mkdir() { :; }; sleep() { :; }; pkill() { :; }; flock() { :; }; tail() { :; }
            wmctrl() { [ "$1" = -lx ] && echo "$WINDOW"; }
            python3() { [ $# = 3 ] && echo "waits $2 s for process $3" >&2; return 1; }
            setsid() { :; }
            WINDOW='0x1 0 chromium.Chromium host page'

            """;

        [BashTheory]
        [InlineData("D", false)]
        [InlineData("Sl", false)]
        [InlineData("Z", true)]
        public async Task ALiveBrowserThatWillNotEndKeepsItsProfileAndAnEndedOneDoesNot(string state, bool opens)
        {
            var (exit, output) = await RunAsync(Computer + $"ps() {{ echo {state}; }}\n" + ContainerOrchestrator.BrowserLaunchScriptForExec);
            Assert.Equal(opens ? 0 : 1, exit);
            if (opens)
            {
                Assert.Contains("browser-started", output); // its debugger never answers, but its window is there
                Assert.Matches(@"waits (10[0-5]|9\d) s for process \d+", output);
            }
            else Assert.Contains($"still owns the profile after TERM/KILL (process state: {state}); singleton markers were not removed", output);
        }

        [BashTheory]
        [InlineData("Z")]
        public async Task ABrowserWithNeitherDebuggerNorWindowIsReported(string state)
        {
            var (exit, output) = await RunAsync(Computer + $"WINDOW=\nps() {{ echo {state}; }}\n" + ContainerOrchestrator.BrowserLaunchScriptForExec);
            Assert.Equal(1, exit);
            Assert.Matches(@"waits (10[0-5]|9\d) s for process \d+", output);
            Assert.Contains("Chromium failed to expose CDP after a single supervised launch.", output);
        }

        // Bash as process 1 collects ended processes; the computer must still end with its screen server, and stop when told to.
        [BashTheory]
        [InlineData("sleep 0.2; exit 3", "", 3)]
        [InlineData("trap 'sleep 0.2; exit 7' TERM; while :; do sleep 0.1; done", "( sleep 1; kill -TERM $$; sleep 0.1; kill -TERM $$ ) &", 7)]
        public async Task TheComputerEndsWithItsScreenServerAndPassesAStopOnToIt(string screenServer, string outside, int exit)
        {
            string entrypoint = await File.ReadAllTextAsync(Path.Combine(ContainerDesktopManager.ResolveBuildContextDirectory(), "desktop-entrypoint.sh"));
            Assert.DoesNotContain("exec x11vnc", entrypoint);
            string end = entrypoint[entrypoint.LastIndexOf("\nx11vnc ", StringComparison.Ordinal)..];
            string folder = Path.Combine(Path.GetTempPath(), "screen-server-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            try
            {
                await File.WriteAllTextAsync(Path.Combine(folder, "x11vnc"), "#!/bin/bash\n" + screenServer + "\n");
                string path = folder.Replace('\\', '/');
                var result = await RunAsync($"set -uo pipefail\nVNC_AUTH=(-nopw)\nx11vnc() {{ exec bash '{path}/x11vnc'; }}\n{outside}\n{end}");
                Assert.True(exit == result.ExitCode, $"{result.ExitCode} {result.Output}");
            }
            finally { Directory.Delete(folder, true); }
        }
    }
}
