using Omnipotent.Services.KliveLLM;
using Omnipotent.Services.OmniBlox.Agents;
using Omnipotent.Services.OmniBlox.Assets;
using Omnipotent.Services.OmniBlox.Core;
using Omnipotent.Services.OmniBlox.Rbx;
using Omnipotent.Services.OmniBlox.Roblox;
using Xunit;
using LlmTurn = Omnipotent.Services.OmniBlox.Agents.LlmTurn;

namespace Omnipotent.Tests.OmniBlox
{
    /// <summary>
    /// The labeller's calls run on its own KliveLLM lane, but it asked whether the studio agents' lane was open: while only
    /// its own was refused, it read pictures and sent calls that could not be answered.
    /// </summary>
    public class LabellerLaneTests
    {
        // None is FakeRoblox.AssetId: its search returns that one with 120 votes, which would put it last in the queue.
        private static readonly long[] Ids = Enumerable.Range(910001, 20).Select(i => (long)i).ToArray();

        private sealed class LaneLlm : IOmniBloxLlm
        {
            public bool AgentsOpen = true, LabellerOpen = true;
            public List<string> Queries { get; } = new();
            /// <summary>Everything the first call sent: prompts, pictures and options.</summary>
            public List<string> First { get; } = new();

            public TimeSpan PrefixLifetime => TimeSpan.FromMinutes(5);
            public bool HasSpareCapacity() => true;

            public Task<(bool Ok, string? Reason)> CheckAvailableAsync(CancellationToken ct, LlmCaller? lane = null)
            {
                bool open = lane == LlmConsumerCatalog.Callers.OmniBloxLabeller ? LabellerOpen : AgentsOpen;
                return Task.FromResult(open ? (true, (string?)null) : (false, "paused (test)"));
            }

            private void Note(string text) { if (Queries.Count == 0) First.Add(text); }
            private static string Pictures(IReadOnlyList<byte[]>? images) => string.Join(",", (images ?? Array.Empty<byte[]>()).Select(b => Convert.ToBase64String(b)));

            public void StartSession(string sessionId, string systemPrompt) => Note("system " + systemPrompt);
            public void AppendUser(string sessionId, string text, IReadOnlyList<byte[]>? images = null) => Note("stamped " + text + Pictures(images));
            public void AppendStableUser(string sessionId, string text, IReadOnlyList<byte[]>? images = null) => Note("user " + text + Pictures(images));
            public void AppendAssistant(string sessionId, string text) => Note("assistant " + text);
            public void AppendToolResult(string sessionId, string toolCallId, string toolName, string content) { }

            public Task<LlmTurn> QueryAsync(string sessionId, IReadOnlyList<ToolDefinition> tools, LlmCallOptions options, CancellationToken ct)
            {
                Note($"options {options.MaxTokens} {options.Thinking} {options.WorkClass} {tools.Count}");
                Queries.Add(sessionId);
                return Task.FromResult(LabellerOpen
                    ? new LlmTurn { Success = true, Text = "{\"what\":\"tree\",\"category\":\"nature\",\"style\":\"low-poly\",\"description\":\"A tree.\",\"quality\":6}" }
                    : new LlmTurn { Success = false, Error = "paused (test)" });
            }

            public int DropPictures(string sessionId, int keepNewest) => 0;
            public void EndSession(string sessionId) { }
        }

        private static void Seed(StudioHarness h)
        {
            var library = h.Ctx.Library;
            foreach (long id in Ids)
            {
                library.UpsertDiscovered(new[]
                {
                    new CreatorStoreAsset { AssetId = id, Name = "Tree " + id, AssetTypeId = 10, CategoryPath = "3d__models", CreatorName = "Maker", UpVotes = 2_000_000 - id, Triangles = 400 },
                }, "seed", 0, h.Now);
                var analysis = AssetAnalyzer.Analyze(AssetAnalysisTests.SampleTree(), id, "tree");
                var renders = SchematicRenderer.RenderStandardViews(SchematicRenderer.PrimitivesOf(analysis.Model), 128);
                library.SaveThumbnail(id, renders[^1].Png);
                library.SaveAnalysis(id, RbxXmlWriter.WriteBytes(AssetAnalysisTests.SampleTree()), analysis, renders, 400, h.Now);
            }
        }

        private static AssetHarvester Harvester(StudioHarness h, LaneLlm llm, bool ownLane = true) =>
            new(h.Ctx.Library, h.Ctx.Public, h.Ctx.Cloud, new AssetLabeler(llm), llm, h.Ctx.Store, () => h.Now, _ => { }) { LabellerChecksOwnLane = () => ownLane };

        private static async Task<HarvestStepReport> Steps(StudioHarness h, AssetHarvester harvester, int count)
        {
            HarvestStepReport report = null!;
            for (int i = 0; i < count; i++)
            {
                h.Now += TimeSpan.FromMinutes(1);
                report = await harvester.RunOnceAsync(CancellationToken.None);
            }
            return report;
        }

        [Fact]
        public async Task WhileItsOwnLaneIsRefused_NothingIsSent_NoPictureIsRead_AndNoModelIsMarked()
        {
            using var h = new StudioHarness();
            Seed(h);
            var llm = new LaneLlm { LabellerOpen = false };
            var harvester = Harvester(h, llm);
            // Held open for this test alone: reading any of them would fail, and fail its model.
            var held = Ids.Select(id => new FileStream(h.Ctx.Library.ThumbnailPath(id), FileMode.Open, FileAccess.Read, FileShare.None)).ToList();
            try
            {
                var report = await Steps(h, harvester, 10);
                Assert.Contains("labelling paused: paused (test)", report.Notes);
            }
            finally { held.ForEach(f => f.Dispose()); }
            Assert.Empty(llm.Queries);
            foreach (long id in Ids)
            {
                var rec = h.Ctx.Library.Get(id)!;
                Assert.Equal(AssetStatus.Analyzed, rec.Status);
                Assert.Equal(0, rec.Attempts);
            }

            // It carries on at the first step after the lane opens.
            llm.LabellerOpen = true;
            await Steps(h, harvester, 1);
            Assert.Equal(AssetStatus.Labeled, h.Ctx.Library.Get(Ids[0])!.Status);
        }

        [Fact]
        public async Task TheAgentsLane_NoLongerDecides_UnlessTheSwitchIsOff()
        {
            using var h = new StudioHarness();
            Seed(h);
            var refused = new LaneLlm { AgentsOpen = false };
            await Steps(h, Harvester(h, refused, ownLane: false), 1);
            Assert.Empty(refused.Queries);
            await Steps(h, Harvester(h, refused), 1);
            Assert.NotEmpty(refused.Queries);

            var wasted = new LaneLlm { LabellerOpen = false };
            await Steps(h, Harvester(h, wasted, ownLane: false), 1);
            Assert.NotEmpty(wasted.Queries); // as before: calls that can only be refused
        }

        [Fact]
        public async Task WithBothLanesOpen_TheFirstRequestIsTheSame_WithTheSwitchOnOrOff()
        {
            async Task<List<string>> First(bool ownLane)
            {
                using var h = new StudioHarness();
                Seed(h);
                var llm = new LaneLlm();
                await Steps(h, Harvester(h, llm, ownLane), 1);
                Assert.NotEmpty(llm.Queries);
                return llm.First;
            }
            Assert.Equal(await First(false), await First(true));
        }
    }
}
