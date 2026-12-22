using Omnipotent.Services.SeleniumManager;
using OpenQA.Selenium;
using static Omnipotent.Profiles.KMProfileManager;
using SeleniumMgr = Omnipotent.Services.SeleniumManager.SeleniumManager;

namespace Omnipotent.Services.KliveMultiTool.Tools
{
    public class YoutubeViewBot : KliveTool
    {
        internal const int MaxViewCount = 10_000;

        public YoutubeViewBot()
        {
            Name = "YoutubeViewBot";
            Description = "Opens parallel headless Chrome instances to watch a YouTube video (muted) for 2 minutes each.";
        }

        public override Omnipotent.Profiles.ProfileRank LegacyRank => Omnipotent.Profiles.ProfileRank.Klives;

        [KliveObservable("Active Instances")]
        public int ActiveInstances { get; private set; }

        [KliveObservable("Completed Views")]
        public int CompletedViews { get; private set; }

        [KliveObservable("Failed Views")]
        public int FailedViews { get; private set; }

        [KliveObservable("Status")]
        public string Status { get; private set; } = "Idle";

        [KliveFunction("Run View Bot", "Launches N headless Chrome instances to watch the given YouTube URL for 2 minutes each (muted).")]
        public async Task<KliveToolResult> RunViewBot(
            [KliveParam(Description = "Full YouTube video URL (e.g. https://www.youtube.com/watch?v=xxxxx)", Required = true)] string url,
            [KliveParam(Description = "Number of views to generate", Type = KliveToolParameterType.Int, Min = 1, Max = MaxViewCount, Required = true)] int viewCount,
            [KliveParam(Description = "Max parallel instances running at once", Type = KliveToolParameterType.Slider, Min = 1, Max = 20, Step = 1, Required = false, DefaultValue = "5")] int concurrency = 5)
        {
            if (!IsYoutubeUrl(url))
                return KliveToolResult.Fail("Invalid YouTube URL.");

            if (viewCount < 1)
                return KliveToolResult.Fail("viewCount must be at least 1.");

            if (viewCount > MaxViewCount)
                return KliveToolResult.Fail($"viewCount must be at most {MaxViewCount}.");

            concurrency = Math.Clamp(concurrency, 1, 20);

            await Log($"YoutubeViewBot starting: {viewCount} views, concurrency={concurrency}, url={url}");

            var seleniumManager = await Parent.GetSeleniumManager();
            var summary = await RunViews(viewCount, concurrency,
                (index, ct) => WatchVideo(url, index, seleniumManager, ct), JobCancellationToken);
            await Log(summary);
            return KliveToolResult.Ok(summary);
        }

        internal static bool IsYoutubeUrl(string? url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
            && (uri.Host.Equals("youtube.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.EndsWith(".youtube.com", StringComparison.OrdinalIgnoreCase)
                || uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// Runs <paramref name="watch"/> once per view on at most <paramref name="concurrency"/> workers. Cancelling
        /// starts no further views, ends the ones under way (counted as neither completed nor failed) and throws.
        /// </summary>
        internal async Task<string> RunViews(int viewCount, int concurrency, Func<int, CancellationToken, Task<bool>> watch, CancellationToken ct)
        {
            int succeeded = 0, failed = 0, started = 0;

            lock (_stateLock)
            {
                // The observables cover every run in progress; only a run that starts alone clears the last one's.
                if (_activeRuns++ == 0)
                {
                    CompletedViews = 0;
                    FailedViews = 0;
                    _totalViews = 0;
                }
                _totalViews += viewCount;
                Status = RunningStatus();
            }

            async Task Worker()
            {
                while (!ct.IsCancellationRequested)
                {
                    int index = Interlocked.Increment(ref started) - 1;
                    if (index >= viewCount) return;

                    lock (_stateLock) ActiveInstances++;
                    bool? success = null;
                    try
                    {
                        success = await watch(index, ct);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                    finally
                    {
                        lock (_stateLock)
                        {
                            ActiveInstances--;
                            if (success == true) { succeeded++; CompletedViews++; }
                            else if (success == false) { failed++; FailedViews++; }
                            Status = RunningStatus();
                        }
                    }
                }
            }

            try
            {
                await Task.WhenAll(Enumerable.Range(0, Math.Min(concurrency, viewCount)).Select(_ => Worker()));
            }
            finally
            {
                lock (_stateLock)
                {
                    _activeRuns--;
                    // A cancelled run's unwatched views no longer count towards what the other runs have left.
                    _totalViews -= viewCount - succeeded - failed;
                    Status = _activeRuns > 0
                        ? RunningStatus()
                        : $"{(ct.IsCancellationRequested ? "Cancelled" : "Done")} — {CompletedViews} succeeded, {FailedViews} failed";
                }
            }

            if (succeeded + failed < viewCount) ct.ThrowIfCancellationRequested();
            return $"Done — {succeeded} succeeded, {failed} failed";
        }

        private string RunningStatus() => $"Running — {CompletedViews + FailedViews}/{_totalViews} complete";

        /// <summary>One view in its own Chrome. False when it failed (already logged); throws when cancelled.</summary>
        private async Task<bool> WatchVideo(string url, int index, SeleniumMgr seleniumManager, CancellationToken ct)
        {
            SeleniumMgr.SeleniumObject? seleniumObject = null;
            try
            {
                seleniumObject = seleniumManager.CreateSeleniumObject($"YoutubeViewBot-{index}", TimeSpan.FromMinutes(5));
                seleniumObject.AddArgumentToOptions("--mute-audio");
                seleniumObject.AddArgumentToOptions("--autoplay-policy=no-user-gesture-required");
                seleniumObject.AddArgumentToOptions("--disable-dev-shm-usage");
                seleniumObject.AddArgumentToOptions("--disable-gpu");
                seleniumObject.AddArgumentToOptions("--window-size=1280,720");
                seleniumObject.AddArgumentToOptions("--disable-blink-features=AutomationControlled");

                var driver = seleniumObject.UseChromeDriver();
                ct.ThrowIfCancellationRequested();
                driver.Navigate().GoToUrl(url);

                // Wait for page load then dismiss consent dialogs (EU region)
                await Task.Delay(3000, ct);
                TryDismissConsent(driver);

                // Send mute key to player as a fallback (--mute-audio handles audio at OS level)
                await Task.Delay(2000, ct);
                TryMute(driver);

                // Watch for 2 minutes
                await Task.Delay(TimeSpan.FromMinutes(2), ct);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                await LogError(ex, $"View instance {index} failed");
                return false;
            }
            finally
            {
                if (seleniumObject != null)
                    seleniumManager.StopUsingSeleniumObject(seleniumObject);
            }
        }

        private static void TryDismissConsent(IWebDriver driver)
        {
            try
            {
                var btn = driver.FindElement(By.CssSelector("button[aria-label*='Accept'], button[aria-label*='Agree'], form[action*='consent'] button"));
                btn.Click();
            }
            catch { /* not present */ }
        }

        private static void TryMute(IWebDriver driver)
        {
            try
            {
                var player = driver.FindElement(By.CssSelector("#movie_player, .html5-video-player"));
                player.SendKeys("m");
            }
            catch { /* player not ready */ }
        }

        // Guards the observables and the fields below, which concurrent views and runs share
        private readonly object _stateLock = new();
        private int _activeRuns;
        private int _totalViews;
    }
}
