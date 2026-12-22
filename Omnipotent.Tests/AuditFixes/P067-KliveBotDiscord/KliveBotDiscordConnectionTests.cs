using DSharpPlus;
using Bot = Omnipotent.Services.KliveBot_Discord.KliveBotDiscord;

namespace Omnipotent.Tests.AuditFixes.P067_KliveBotDiscord
{
    /// <summary>KliveBot keeps one Discord client and one connect at a time across restarts, and
    /// comes back from a dead gateway or a corrected token. No test reaches Discord.</summary>
    public sealed class KliveBotDiscordConnectionTests
    {
        private sealed class TestBot : Bot
        {
            public string Token = "token-a";
            public bool Intents = true;
            public Func<Task> Connect = () => Task.CompletedTask;
            public readonly List<DiscordClient> Connects = new();

            internal override Task<(string Token, bool PrivilegedIntents)> ReadConnectionSettingsAsync() =>
                Task.FromResult((Token, Intents));

            internal override Task ConnectClientAsync(DiscordClient client)
            {
                lock (Connects) Connects.Add(client);
                return Connect();
            }

            internal override Task LoadVariables() => Task.CompletedTask;

            public void Run() => ServiceMain();
            public void Stop() => cancellationToken.Cancel();
            public void Restart()
            {
                Stop();
                cancellationToken = new CancellationTokenSource();
                Run();
            }
        }

        private static async Task Until(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (!condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "timed out");
                await Task.Delay(20);
            }
        }

        [Fact]
        public async Task ARestartDuringAPendingConnectWaitsForItInsteadOfConnectingAgain()
        {
            var discordIsBack = new TaskCompletionSource();
            var bot = new TestBot { Connect = () => discordIsBack.Task };
            bot.Run();
            await Until(() => bot.Connects.Count == 1);
            bot.Restart();
            bot.Restart();
            await Task.Delay(200);
            Assert.Single(bot.Connects);

            discordIsBack.SetResult();
            await Until(() => bot.Client != null);
            await (await bot.StartClientAsync(default)).WaitAsync(TimeSpan.FromMilliseconds(50))
                .ContinueWith(t => Assert.IsType<TimeoutException>(t.Exception!.InnerException));
            Assert.Single(bot.Connects);
            Assert.Same(bot.Connects[0], bot.Client);
            bot.Stop();
        }

        [Fact]
        public async Task ARefusedTokenIsReadAgainAndItsClientIsNeverPublished()
        {
            var bot = new TestBot { Connect = () => Task.FromException(new Exception("Authentication failed.")) };
            await Assert.ThrowsAsync<Exception>(() => bot.StartClientAsync(default));
            Assert.Null(bot.Client);

            bot.Token = "token-b";
            bot.Connect = () => Task.CompletedTask;
            await bot.StartClientAsync(default);
            Assert.Equal(2, bot.Connects.Count);
            Assert.NotSame(bot.Connects[0], bot.Client);
            Assert.Same(bot.Connects[1], bot.Client);
        }

        [Theory]
        [InlineData(4004)]
        [InlineData(4009)]
        [InlineData(4014)]
        public async Task AStartReconnectsTheSameClientAfterACloseDSharpPlusGivesUpOn(int closeCode)
        {
            var bot = new TestBot();
            var gaveUp = await bot.StartClientAsync(default);
            var client = bot.Client;
            bot.OnGatewayClosed(client, closeCode, "");
            Assert.Equal(closeCode, await gaveUp.WaitAsync(TimeSpan.FromSeconds(5)));

            gaveUp = await bot.StartClientAsync(default);
            Assert.False(gaveUp.IsCompleted);
            Assert.Equal(2, bot.Connects.Count);
            Assert.Same(client, bot.Client);
        }

        [Fact]
        public async Task AStartLeavesALiveOrSelfReconnectingClientAlone()
        {
            var bot = new TestBot();
            var gaveUp = await bot.StartClientAsync(default);
            bot.OnGatewayClosed(bot.Client, 1006, "");
            bot.OnGatewayClosed(bot.Client, 4000, "");
            Assert.False(gaveUp.IsCompleted);

            await bot.StartClientAsync(default);
            Assert.Single(bot.Connects);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task AChangedTokenOrIntentsSettingBuildsANewClientOnTheNextStart(bool changeToken)
        {
            var bot = new TestBot();
            await bot.StartClientAsync(default);
            var old = bot.Client;
            if (changeToken) bot.Token = "token-b"; else bot.Intents = false;

            await bot.StartClientAsync(default);
            Assert.NotSame(old, bot.Client);
            Assert.Equal(2, bot.Connects.Count);

            // A late close of the old client says nothing about the new one.
            bot.OnGatewayClosed(old, 4004, "");
            await bot.StartClientAsync(default);
            Assert.Equal(2, bot.Connects.Count);
        }

        [Fact]
        public async Task ACorrectedTokenReplacesAClientStillWaitingForDiscord()
        {
            var bot = new TestBot { Connect = () => new TaskCompletionSource().Task };
            using var stopped = new CancellationTokenSource();
            var firstRun = bot.StartClientAsync(stopped.Token);
            await Until(() => bot.Connects.Count == 1);
            stopped.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => firstRun);

            bot.Token = "token-b";
            bot.Connect = () => Task.CompletedTask;
            await bot.StartClientAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, bot.Connects.Count);
            Assert.Same(bot.Connects[1], bot.Client);
        }

        [Fact]
        public async Task AStoppedRunNeitherBuildsNorConnects()
        {
            var bot = new TestBot();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => bot.StartClientAsync(new CancellationToken(true)));
            Assert.Empty(bot.Connects);
            Assert.Null(bot.Client);
        }

        [Fact]
        public void OnlyCloseCodesDiscordCallsFinalNeedKlives()
        {
            Assert.All(new[] { 4004, 4010, 4011, 4012, 4013, 4014 }, c => Assert.True(Bot.NeedsNewTokenOrSettings(c)));
            Assert.All(new[] { 4001, 4007, 4008, 4009 }, c => Assert.False(Bot.NeedsNewTokenOrSettings(c)));
        }
    }
}
