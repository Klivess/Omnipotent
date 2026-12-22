using System.Diagnostics;
using Omnipotent.Service_Manager;

namespace Omnipotent.Tests.AuditFixes.P025_Core
{
    public class TerminalCommandTests
    {
        [Fact]
        public void Command_ReportsItsExitCodeAndAllOutput()
        {
            var record = new OmniServiceMonitor.CommandRecord { Command = "(for /l %i in (1,1,300) do @echo line %i) & exit /b 3" };
            OmniServiceMonitor.RunCommand(record);
            Assert.Equal(3, record.ExitCode);
            Assert.Equal("error", record.Status);
            Assert.Contains("line 300", record.Output);
        }

        [Fact]
        public void Command_ThatLeavesAChildRunning_CompletesWithoutKillingIt()
        {
            // The child inherits the redirected pipes and holds them open for about 12 s.
            var record = new OmniServiceMonitor.CommandRecord { Command = "start /b ping -n 13 127.0.0.1 & echo started" };
            var sw = Stopwatch.StartNew();
            OmniServiceMonitor.RunCommand(record);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
            Assert.Equal("completed", record.Status);
            Assert.Equal(0, record.ExitCode);
            Assert.Contains("started", record.Output);
        }

        [Fact]
        public void Command_ThatOutlastsTheTimeout_IsKilledAndKeepsItsOutput()
        {
            var record = new OmniServiceMonitor.CommandRecord { Command = "echo first & ping -n 30 127.0.0.1" };
            var sw = Stopwatch.StartNew();
            OmniServiceMonitor.RunCommand(record, timeoutMs: 1500);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(15), $"took {sw.Elapsed}");
            Assert.Equal(-1, record.ExitCode);
            Assert.Contains("first", record.Output);
            Assert.Contains("timeout", record.Error);
        }

        [Fact]
        public async Task SessionCommand_ThatHonoursStop_LeavesTheSessionUsable()
        {
            var monitor = new OmniServiceMonitor { TerminalSessionCommandTimeout = TimeSpan.FromSeconds(2) };
            var session = await monitor.CreateTerminalSessionAsync("tester");
            var record = await monitor.ExecuteTerminalSessionCommandAsync(session, "tester", "Start-Sleep 60");
            Assert.Equal("error", record.Status);
            Assert.False(session.Closed);

            monitor.TerminalSessionCommandTimeout = TimeSpan.FromMinutes(1);
            var next = await monitor.ExecuteTerminalSessionCommandAsync(session, "tester", "'still ' + 'here'");
            Assert.Equal("still here", next.Output);
            session.Dispose();
        }

        [Fact]
        public async Task SessionCommand_ThatIgnoresStop_ReturnsAndGivesTheSessionUp()
        {
            var monitor = new OmniServiceMonitor
            {
                TerminalSessionCommandTimeout = TimeSpan.FromSeconds(1),
                TerminalSessionStopTimeout = TimeSpan.FromSeconds(1),
            };
            var session = await monitor.CreateTerminalSessionAsync("tester");
            var run = monitor.ExecuteTerminalSessionCommandAsync(session, "tester", "[Threading.Thread]::Sleep(15000)");
            Assert.Same(run, await Task.WhenAny(run, Task.Delay(10_000)));
            var record = await run;
            Assert.Equal("error", record.Status);
            Assert.Contains("session was closed", record.Error);

            var next = await monitor.ExecuteTerminalSessionCommandAsync(session, "tester", "'x'");
            Assert.Contains("closed", next.Error);

            var sw = Stopwatch.StartNew();
            session.Dispose();
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"Dispose took {sw.Elapsed}");
        }

        [Fact]
        public async Task SessionCommand_WithASyntaxError_ShowsItToTheTerminalUser()
        {
            var monitor = new OmniServiceMonitor();
            var session = await monitor.CreateTerminalSessionAsync("tester");
            var record = await monitor.ExecuteTerminalSessionCommandAsync(session, "tester", "$env:TOKEN = 'abc");
            Assert.Equal("error", record.Status);
            Assert.Contains("Execution error", record.Error);
            session.Dispose();
        }
    }
}
