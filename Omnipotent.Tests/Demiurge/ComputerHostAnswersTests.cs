using System.Net;
using System.Text;
using Docker.DotNet;
using Omnipotent.Services.Demiurge.Containers;

namespace Omnipotent.Tests.Demiurge
{
    /// <summary>The pages about agent computers do not wait for a Docker that is slow or gone.</summary>
    [Collection("DemiurgeSerial")]
    public sealed class ComputerHostAnswersTests : IDisposable
    {
        private readonly string folder = Path.Combine(Path.GetTempPath(), "computer-host-answers-" + Guid.NewGuid().ToString("N"));
        private readonly List<IDisposable> toDispose = new();

        private ContainerDesktopManager Manager(HttpMessageHandler docker)
        {
            var client = new DockerClientConfiguration(new Uri("http://localhost"), new ComputerSupervisionTests.FakeCredentials(docker)).CreateClient();
            toDispose.Add(client);
            var registry = new ContainerRegistry(_ => { }, Path.Combine(folder, "registry.json"));
            return new ContainerDesktopManager(registry, new ContainerOrchestrator(registry, client, StewardContainerConfig.DockerUriDefault),
                new DockerRecoveryTests.FakeHost { Engine = DockerEngineState.Answering });
        }

        public void Dispose()
        {
            foreach (var item in toDispose) item.Dispose();
            if (Directory.Exists(folder)) Directory.Delete(folder, true);
        }

        [Fact]
        public async Task OnceMatchedWithDockerTheListIsKnown_AlsoWhenDockerGoesAway()
        {
            using var docker = new ComputerSupervisionTests.FakeDocker { Down = true };
            var manager = Manager(docker);
            await Assert.ThrowsAnyAsync<Exception>(() => manager.ReconcileAsync());
            Assert.False(manager.ReconciledOnce);

            docker.Down = false;
            await manager.ReconcileAsync(); // any path: start-up, supervision, the hourly clean-up
            Assert.True(manager.ReconciledOnce);

            docker.Down = true;
            await Assert.ThrowsAnyAsync<Exception>(() => manager.ReconcileAsync());
            Assert.True(manager.ReconciledOnce);
            Assert.False(Manager(docker).ReconciledOnce); // a restart begins again
            manager.StopSupervision();
        }

        [Fact]
        public async Task TheHealthPageAnswersWhileDockerHangs_AndItsReadersShareOneLook()
        {
            using var docker = new SlowDocker();
            var manager = Manager(docker);
            var clock = System.Diagnostics.Stopwatch.StartNew();
            await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => manager.GetHostHealthAsync())).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(8), clock.Elapsed.ToString()); // one look alone is given ten
            Assert.Equal(1, docker.Count("/_ping"));
            Assert.InRange(docker.Count("/info"), 0, 1);

            // What the look finds is there for the next poll.
            docker.Answer.TrySetResult();
            for (int i = 0; i < 500 && manager.Orchestrator.AnsweredUtc == DateTime.MinValue; i++) await Task.Delay(20);
            Assert.NotEqual(DateTime.MinValue, manager.Orchestrator.AnsweredUtc);
            string health = "";
            for (int i = 0; i < 100 && !health.Contains("\"daemonMemoryGB\":8"); i++)
            {
                health = System.Text.Json.JsonSerializer.Serialize(await manager.GetHostHealthAsync());
                await Task.Delay(20);
            }
            Assert.Contains("\"daemonMemoryGB\":8", health);
            Assert.Equal(1, docker.Count("/_ping"));
            manager.StopSupervision();
        }

        /// <summary>Takes every request and answers none until told to.</summary>
        private sealed class SlowDocker : HttpMessageHandler
        {
            public readonly TaskCompletionSource Answer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly List<string> asked = new();
            public int Count(string what) { lock (asked) return asked.Count(p => p.EndsWith(what)); }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                string path = request.RequestUri!.AbsolutePath;
                lock (asked) asked.Add(path);
                await Answer.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(path.EndsWith("/info") ? $"{{\"MemTotal\":{8L << 30}}}" : "OK", Encoding.UTF8, "application/json"),
                };
            }
        }
    }
}
