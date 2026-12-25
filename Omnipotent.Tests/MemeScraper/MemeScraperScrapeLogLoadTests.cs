using Newtonsoft.Json;
using Omnipotent.Services.MemeScraper;
using Report = Omnipotent.Services.MemeScraper.MemeScraper.ScrapeReport;

namespace Omnipotent.Tests.MemeScraper
{
    /// <summary>
    /// The scrape history loads beside the rest of the scraper, so scrapes can end while it does: every report is kept
    /// exactly once, whatever finishes first and whatever fails.
    /// </summary>
    public class MemeScraperScrapeLogLoadTests : IDisposable
    {
        private static readonly DateTime Now = new(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc);
        private readonly string dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "memescraper-load-" + Guid.NewGuid().ToString("N"))).FullName;
        private string LogPath => Path.Combine(dir, "ScrapeHistory.jsonl");

        public void Dispose()
        {
            try { Directory.Delete(dir, true); } catch { }
        }

        private static Report Scrape(int n) => new() { Username = "u" + n, AccountID = "1", Trigger = "schedule", StartedUtc = Now.AddMinutes(n), FinishedUtc = Now.AddMinutes(n).AddSeconds(30) };

        private void WriteOld(int count) => File.WriteAllLines(LogPath, Enumerable.Range(0, count).Select(n => JsonConvert.SerializeObject(Scrape(n))));

        private static IEnumerable<string> Names(int count) => Enumerable.Range(0, count).Select(n => "u" + n);

        [Fact]
        public async Task ScrapesThatEndDuringTheLoad_AreKeptExactlyOnce()
        {
            for (int round = 0; round < 10; round++)
            {
                WriteOld(300);
                var log = new MemeScraperScrapeLog(LogPath);
                var load = Task.Run(() => log.LoadAsync());
                for (int n = 300; n < 330; n++) await log.AppendAsync(Scrape(n));
                Assert.Equal(0, await load);
                Assert.Equal(Names(330), log.Snapshot().Select(r => r.Username));

                var restarted = new MemeScraperScrapeLog(LogPath);
                Assert.Equal(0, await restarted.LoadAsync());
                Assert.Equal(Names(330), restarted.Snapshot().Select(r => r.Username));
            }
        }

        [Fact]
        public async Task LoadingAgain_AsAServiceRestartDoes_AddsNothingTwice()
        {
            WriteOld(5);
            await File.AppendAllTextAsync(LogPath, "{\"Username\":\"u5\",\"StartedUtc\":\"2026-12-25T12:05:00Z\"}\n"); // written before the other fields existed
            var log = new MemeScraperScrapeLog(LogPath);
            await log.LoadAsync();
            await log.AppendAsync(Scrape(6));
            await log.LoadAsync();
            Assert.Equal(Names(7), log.Snapshot().Select(r => r.Username));
        }

        [Fact]
        public async Task AfterAFailedLoad_ScrapesAreAdded_AndTheOldLinesStay()
        {
            WriteOld(5);
            var log = new MemeScraperScrapeLog(LogPath, maxEntries: 3);
            using (new FileStream(LogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                await Assert.ThrowsAsync<IOException>(() => log.LoadAsync());
            Assert.False(log.Loaded);
            for (int n = 5; n < 20; n++) await log.AppendAsync(Scrape(n)); // far past the length that is rewritten
            Assert.Equal(20, File.ReadAllLines(LogPath).Length);

            await log.LoadAsync();
            Assert.Equal(new[] { "u17", "u18", "u19" }, log.Snapshot().Select(r => r.Username));
            await log.AppendAsync(Scrape(20)); // now everything worth keeping is in memory
            Assert.Equal(new[] { "u18", "u19", "u20" }, File.ReadAllLines(LogPath).Select(l => JsonConvert.DeserializeObject<Report>(l)!.Username));
        }

        [Fact]
        public async Task UntilItIsLoaded_WhoeverNeedsItAllIsTold_AndTheRestAnswersAtOnce()
        {
            WriteOld(5);
            var log = new MemeScraperScrapeLog(LogPath);
            using var stop = new CancellationTokenSource();
            using (new FileStream(LogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var first = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                _ = log.StartLoading(TimeSpan.FromHours(1), (_, _) => { }, (_, again) => first.TrySetResult(again), stop.Token);
                Assert.True(await first.Task.WaitAsync(TimeSpan.FromSeconds(30))); // it will try again
                Assert.Contains("still loading", await log.WaitLoadedAsync(TimeSpan.FromMilliseconds(50)));
                Assert.Contains("still loading", await log.WaitLoadedAsync(TimeSpan.FromSeconds(-1)));
                Assert.Empty(log.Latest(50)); // the health page: what there is, without waiting
                Assert.Equal(0, log.Count);
                stop.Cancel();

                // A second failure is final, and says why.
                var tries = new List<bool>();
                await log.StartLoading(TimeSpan.Zero, (_, _) => { }, (_, again) => tries.Add(again), CancellationToken.None);
                Assert.Equal(new[] { true, false }, tries);
                Assert.Contains("failed to load its scrape history", await log.WaitLoadedAsync(TimeSpan.FromSeconds(5)));
            }
            int unreadable = -1;
            var run = log.StartLoading(TimeSpan.Zero, (bad, _) => unreadable = bad, (_, _) => { }, CancellationToken.None);
            Assert.Null(await log.WaitLoadedAsync(TimeSpan.FromSeconds(30)));
            await run;
            Assert.Equal(0, unreadable);
            Assert.Equal(5, log.Count);
        }

        [Fact]
        public async Task ALoadOfARunThatWasQuit_SaysNothing()
        {
            WriteOld(5);
            var log = new MemeScraperScrapeLog(LogPath);
            int heard = 0;
            await log.StartLoading(TimeSpan.Zero, (_, _) => heard++, (_, _) => heard++, new CancellationToken(canceled: true));
            Assert.Equal(0, heard);
            await log.StartLoading(TimeSpan.Zero, (_, _) => heard++, (_, _) => heard++, CancellationToken.None);
            Assert.Equal((1, 5), (heard, log.Count));
        }
    }
}
